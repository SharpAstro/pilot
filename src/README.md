# pilot

pilot runs every flight on a **node**, one per machine: the node owns all state and the long work, and the GUI,
TUI, CLI and home dashboard are clients of it over a per-user local socket. v1 (`pilot.py`, `web/`, `plugins/`,
`tests/` at the repo root) is retired: its Python is still in the tree, and nothing here touches it. The design is
the [Pilot design](https://claude.ai/code/artifact/0ebd8a10-0b5c-475b-a909-2e57815df554) doc, the issue #41.

| Project | What it is |
| --- | --- |
| `Pilot.Contracts` | The wire, shared by the node and every client: `SessionRow`, the snapshot and delta events, commands, `NodeSocket`, `NodeClient`, `NodeMirror`, and the source-generated `PilotJsonContext`. `Fixtures/snapshot.sample.json` is a sample snapshot to draw from without a node. |
| `Pilot.Node` | The node, `pilot-node`: Kestrel on the socket only, native AOT. |
| `Pilot.Node.Tests` | xunit.v3 tests against a real node on a temp socket. |
| `Pilot.Cli` | The CLI, `pilot`: the node's commands, for the controller, workers and scripts, and `pilot mcp`, the same as an MCP server; native AOT. |
| `Pilot.Gui` | The GUI, `pilot-gui`: every session on the machine as a row, live from the node, and a bar to say something to the selected one; on DIR.Lib and SdlVulkan.Renderer, native AOT. |
| `Pilot.Gui.Tests` | xunit.v3 tests rendering the sessions view on the CPU from the sample snapshot, the live feed on a fake stream, the say bar, and a flight's page (its legs, checklists and artifacts) as a view model, on pixels and in cells. |
| `Pilot.Buddy` | The desktop cat, `pilot-buddy` (#1367): a transparent always-on-top window with Grump, that wakes for an ask, good news or trouble; `pilot-buddy mcp` is the stdio form of the watchtower's tools, kept for a config written before PIL1385 (a resumed watchtower keeps its recorded `--mcp-config`) and named by nothing new: the node serves them on `/mcp/buddy`. Native AOT. |

## Build, test, run

From the repo root:

```bash
dotnet build src/Pilot.slnx -c Release
dotnet test src -c Release
dotnet publish src/Pilot.Node -c Release -r win-arm64     # or linux-x64, osx-arm64: one native binary
dotnet publish src/Pilot.Gui -c Release -r win-arm64
```

`Pilot` compiles the sibling `DIR.Lib`, `SdlVulkan.Renderer`, `AppShell`, `Console.Lib`, `LAN.Lib`, `Node.Lib`, `Firebase` and
`Codecs` clones when all of them sit beside this repo, taken together by one switch, `UseLocalSiblings`, and restores the
packages otherwise (a clone missing makes the whole build use packages), as CI does. A Claude Code worktree takes the
packages unless it is given `-p:UseLocalSiblings=true`. `-p:UseLocalSiblings=false` builds against the packages; a
publish with `-r` always does. A project takes a sibling by naming it once, `<SiblingReference Include="DIR.Lib" />` (the
package id; `Repo="Codecs"` when the clone is not named as the id; `Project=` overrides the path), which
`src/Directory.Build.targets` turns into a project reference to the clone or a package reference. The Debug `.Debug` twin
packages (the inspector's types) are taken only by programs and test projects, which list the ids in
`SiblingDebugTwinIds`; a library such as `Pilot.Ui` takes the plain packages.

The Codecs packages (SharpAstro.Png, Jpeg, Webp) ride one variable, `SharpAstroCodecsVersion` (a `4.1.*` wildcard in `src/Directory.Packages.props`: Console 7.0 is built on Codecs 4.1, and a 3.x Png or Raster beside
Codecs.Abstractions 4.x declares RGBAColor32 twice), which a local build floats. CI restores one version instead: `build/codecs_version.py` picks
the newest nuget.org serves complete, every `SharpAstro.*` dependency included (pilot #1813), each `dotnet` command passes it as
`-p:SharpAstroCodecsVersion=<V>`, and `check-assets` checks that the restore held it. A release made by hand does the same, from the repo root:

```bash
python build/codecs_version.py resolve src/Directory.Packages.props SharpAstroCodecsVersion   # prints version=<V> and packages=<ids>
dotnet publish src/Pilot.Node -c Release -r win-x64 -p:SharpAstroCodecsVersion=<V>           # on each project that is published
python build/codecs_version.py check-assets src/Directory.Packages.props SharpAstroCodecsVersion <V> "<packages>" src/*/obj/project.assets.json
```

Run the GUI:

```bash
pilot-gui [--node-socket <path>] [--exit-after 5s]           # the window, live from the node
pilot-gui [--node-socket <path>] --capture out.png [--size 1280x800]   # one CPU frame of the node's rows now, plus out.png.rows.txt
pilot-gui [--node-socket <path>] --capture out.png --page flights --flight TIA1611   # the page of one flight (legs, checklists, artifacts)
pilot-gui [--node-socket <path>] --say <session> <text...>   # say it through the node, print what became of it, exit
pilot-gui --snapshot <file.json> [--capture out.png]         # a snapshot file instead of the node (the contract's sample: Pilot.Contracts/Fixtures)
```

- **Node:** with no node on the default socket, the GUI starts one (`pilot-node` beside it, or the source tree's
  build of the same configuration), detached so it outlives the window; a socket named with `--node-socket` or
  `PILOT_NODE_SOCKET` is only connected to.
- **Rail:** the left rail, as tianwen's, its chords counting down it: Home (Ctrl+1), Chat (Ctrl+2), Sessions (Ctrl+3),
  Flights (Ctrl+4), Repos (Ctrl+5), Background tasks (Ctrl+6), Fleet (Ctrl+7), Settings (Ctrl+8) and 💡 Ideas (Ctrl+9), whose entry carries the count of noted ideas. The Ideas page
  notes an idea from a one-line box (Claude picks its repo, and asks inline with "File in <repo>" buttons when two fit), and shows
  the repos' ideas and open issues by milestone in three views, picked on the same view switch the Flights page has: **List** (the
  default), **Tree grid** and **Canvas**. All three are one board the node's read builds: *Unsorted (Ideas)* first (the noted
  ideas, newest first, bodies as Markdown), then *No milestone*, then every open milestone with its open and closed counts, due
  date and progress. The List pins Unsorted above a handle that resizes the split; the Tree grid has sortable Title, Kind,
  Readiness, Flight, Priority and Age columns with the sections as foldable rows (a sort orders the rows inside each section, never the
  sections) and the picked row's detail with its buttons below; the Canvas has a column for each section, wrapping into lines on a
  narrow window, with a card for each item. Every item has Chat about this, Pin or Unpin (a label on GitHub; pinned items stay first in their section), Priority… (opens Urgent, High, Medium, Low and None; the
  GitHub Priority field, sorted Urgent, High, Medium, unset, Low), Ready? and Open on GitHub, and Suggest milestone unless it already sits in a milestone; an idea
  also has Plan, Drop, Edit, Tidy and Move to repo…; an issue with no flight offers Make flight (create-flight then plan-flight), and a flown one shows its flight's code as a
  link. Collapse all / Expand all fold every group. **Ready?** asks the node whether the item can fly as a flight and shows its answer (✓ ready or ✗ not ready, with the
  reasons); **Suggest milestone**, and Suggest milestones on a section, ask the node for an existing milestone or a new one
  (title and a one-line goal) for each item, and nothing moves until it is accepted, per item or with Accept all. An item dragged
  by its ≡ handle onto a milestone (or onto No milestone) in any view is moved by the node (`set-milestone`); the row stays where
  it is until the node's next read of the repo says it moved. Planned and dropped ideas are folded below.
- **Back:** one Back and Forward for the whole window: **←** and **→** at the top of the rail (disabled when there is nothing to
  go back or forward to), Alt+Left and Alt+Right, and the mouse's back and forward buttons. Every move between places (a
  rail page, a transcript or a flight's page, a link from Home, Fleet, a card, Jobs or Repos) is recorded with the page,
  node filter and selection it left; Escape and the **← Back** pill on a transcript or a flight's page are the same Back.
- **Live:** the window follows the node's event stream, resumes with `since` after a drop, and says so in its header
  while no node answers, trying again every 2 s. The selection follows its session as the rows reorder.
- **The event stream's scope, history and client kind (NodeWire 35):** `?scope=inplay` sends a first snapshot of only what is in play (live
  sessions, flights, open and recently closed cards, queued, running and recently ended jobs); `?client=<kind>` (`gui`, `tui`, `cli`, `mcp`,
  `buddy`, `peer`, `watchtower`) is named in node.log's snapshot line so snapshots per hour by kind can be counted. A client that shows ended rows
  says `history` on the stream and gets paged `snapshotHistory` events (the rest within the node's 7-day client history); an older node ignores
  the scope and sends the whole. Every reader takes in-play: the CLI (`PilotCommand.SnapshotAsync`, `history: true` only for `cards --all`,
  `jobs`, `attachments` and `status --all`; `job <id>` and `status <code>` ask it only when the row is not in play, a flight in the air never;
  `pilot run` reads one stream for its whole run, where it once connected up to 22 times), the MCP resources (history for `cards` and `sessions`), `session wait`
  (history once, for a session not in play), the buddy and the fleet peers. A landed flight's sessions are history: its page asks for them, and the window asks every node's feed (the fleet's
  too) when a view lists history or a jump names a row it lacks. The node writes a history page set only if nothing was published since its copy
  of the rows, else copies again, so a row a delta removed never comes back. A client on another machine is sent no card that shows on the node's own
  machine only (`CardRow.ThisMachineOnly`): in the place of a change of one it gets a `cardsRemoved` with the same number.
- **Say:** type in the bar at the foot (Ctrl+S takes the keyboard there from anywhere) and Enter says it to the selected session (the node's `say`: an idle background
  session is resumed with it, a busy or interactive one gets it as a message). `--say` finds a session by row id,
  session id or its start, or name. With text in the bar, a **Say to all shown (N)** pill in the header says it to every shown row
  `pilot say-all` would pick with its defaults (active, no validators, no watchtower, none archived), after the archived toggle
  and the node pills; the rows of a node this machine may not command are skipped, and the status line sums up (`said to 3, 1 refused`).
- **Inspector:** a Debug build against the sibling clones attaches SdlVulkan.Renderer's debug inspector, so an agent
  can screenshot the real window and drive it. Release builds and package builds leave it out.

Run the node (it stays in the foreground; Ctrl+C stops it):

```bash
pilot-node [--node-socket <path>] [--data <folder>]
curl --unix-socket <path> http://localhost/api/v1/node
```

- **Socket:** `%LOCALAPPDATA%\pilot2\node.sock` on Windows; `$XDG_RUNTIME_DIR/pilot2/node.sock` elsewhere, or
  `~/.local/share/pilot2/node.sock` without one. `--node-socket` or the `PILOT_NODE_SOCKET` variable names another.
- **One node per socket:** `node.lock` beside the socket admits one node; a second exits with code 3 and says which
  node holds it.
- **Data:** `%LOCALAPPDATA%\pilot2` or `~/.local/share/pilot2` unless `--data` names another. The store is its
  `store` folder, the node its only writer: `snapshot.json` (the state as of a number, replaced atomically),
  `journal.jsonl` (each change after it, appended and flushed; folded into a new snapshot every 4096), and
  `blackbox.jsonl` (one line per command: when, who, verb, target, and what became of it; never compacted). A restart,
  a crash included, carries on with the same stream, the same numbers and every record.
- **A start that cannot read the store does not stop the node.** Each compaction first keeps the snapshot and the journal as
  `snapshot.json.bak-<seq>` and `journal.jsonl.bak-<seq>` (the last 3 of each): together the state as of `<seq>`. When
  loading `store.json`, `snapshot.json` and `journal.jsonl`, or replaying them into the node's state, fails for any reason
  but one (a store written by a newer node is still refused, with nothing moved, and the node exits with its message), the
  node moves those three files into `store/unreadable-<UTC stamp>/` (nothing is deleted, and they are there byte for
  byte), starts from the newest backup pair that loads (the older ones next, an empty store last; a pair that does not
  load goes into the same folder), and rings one Ring card of kind `store`. The card, and one line in `logs/node.log` and
  `node-start.log`, name the folder, the backup it started from, what was lost (the seqs after that backup) and the error.
  The backup is copied, not consumed, and the restored state gets a stream of its own, so a client that held a lost
  number takes a snapshot. `decisions.jsonl` is not moved: a line of it the build cannot read still stops the start. A
  store nothing can start from is put back as it was found, and the node stops with the first error.
- **Logs:** `logs/gui.log` (pilot-gui) and `logs/node.log` (pilot-node) in the pilot2 folder, a timestamp on each line,
  each rolled to `<name>.1.log` at 4 MB (one old file is kept). Neither writes to stderr; only a catastrophic error the
  log cannot take (the log cannot be opened, or the process dies before it can write) goes there. `pilot logs [gui|node]
  [--tail N]` prints the last 50 lines (or N, taking the rest from the rolled file when the current one is short) of
  each, under a heading with the machine's name and its path. This machine's are read from the files and need no node;
  with `--node` (or `PILOT_NODE`) another node's are read through its `GET /api/v1/logs`, and a node too old to have it
  is an error saying so.
- **Every end leaves evidence (#1377):** `node-run.json` in the data folder is the run record: written at start (pid, start,
  version, parent, how it was started, whether it sits in a kill-on-close job) and given an exit reason by each planned way
  out (the stop, a restart, an update swap, a rollback, a store too new, a signal, an unhandled exception). `node.log` also
  says an unhandled or unobserved exception, a console control event or signal (CTRL_C, CTRL_BREAK, CTRL_CLOSE, LOGOFF or
  SHUTDOWN on Windows) and the process exit code, each flushed before its handler returns, and at start the parent process
  and the job object. A start that finds a record with no reason logs the previous pid, its last log line and the gap and
  rings one "The node was down N min" card (when the watchdog restarted the node, the title carries the watchdog's own measure from the
  death to the restart, and the card says how long before it the last line was logged); a clean end rings none, and so does a
  person's CTRL_C, while a console close (CTRL_CLOSE, SIGHUP) or a logoff reads as ended from outside and still rings.
  When the machine booted after that last line (the boot is asked once through `NodeExitRecord.Machine`: the System event log on Windows, with the clock minus
  `TickCount64` as the fallback, `btime` on Linux), the end is named as the machine's restart on a `machine-restart` card instead (#1765):
  its title gives the boot time and the node's wait, its gap has two parts (the machine down, shutdown to boot or at most from the
  last line; the node's wait, boot to this start), and nothing counts from the last log line. A restart by the signed-in user or the
  power button that the node followed within 15 min is a Handled line, any other restart is for you, and a wait past 15 min says the
  node starts only at logon and names the options (the sign-in after an update, or a task at boot). The node-down card is for an end
  with no boot after it, and a watchdog restart is never a machine restart.
  A Windows shutdown, restart or logoff is the record's exit reason too (#1765): a console process gets no CTRL_SHUTDOWN or CTRL_LOGOFF, so
  `SessionEndWatcher` keeps a hidden top-level window on its own thread (blocking in `GetMessage`, never a poll) that answers
  WM_QUERYENDSESSION and, on WM_ENDSESSION, writes `windows session end: shutdown or restart` or `logoff` with the ENDSESSION flags and one
  node.log line (an `ENDSESSION_CLOSEAPP` is the Restart Manager closing one app, only logged, no reason). The next start treats it as an unclean end; the event log is asked from 10 min before its `EndedAt` (`SessionEndLookback`, never before the node started), since Windows logs 1074 before it sends WM_ENDSESSION and the watcher's own line is the last log line, and `EndedAt` stays the machine's shutdown time when no 1074 is found.
  On Windows the boot and the shutdown come from the System event log (`MachineRestarts`, one `wevtutil qe System` child process, run
  only for an unclean end, 5 s deadline): User32 1074 gives each shutdown after the last line (process, user, restart or power off,
  reason code), Kernel-General 12 the boot (preferred over `TickCount64`, which a Fast Startup shutdown does not reset); StartMenuExperienceHost or explorer for the signed-in user, and winlogon's power off for
  NT AUTHORITY\SYSTEM with no planned flag (the power button), are the person's (a Handled line when the node followed within 15 min);
  MoUsoCoreWorker, TrustedInstaller, usoclient and wuauclt are Windows Update, anything else unknown, and both are for you. Several
  restarts in the gap are each named; the machine down runs from the first shutdown to the last boot. A shutdown with no boot event
  still names a restart. A failed or timed-out read falls back to the `TickCount64` boot and says why in one `node.log` line.
  A refused second start (already running) writes no reason to the record, since it never took the lock and the record is the
  live holder's; its reason is the line in `node-start.log` (and `node.log`). A node in a kill-on-close job rings a card naming its
  parent, since that job's owner ending takes it down. The silent exits on SE1 on 2026-11-27 left no line before the gap in
  `node.log` (a start at 00:31 follows the 19:05 start with no stop line between them either), and the logs hold no update
  swap, stray kill or exception at those times, so the cause is not proven from them. Evidence that narrows it: `logs/node.1.log` has, at 00:29:13, `watchtower: the stream session 34529b06 exited (-1073741510)`,
  that is `0xC000013A` (STATUS_CONTROL_C_EXIT), a console control event, 2 minutes before the node's last line and the 00:31:07 start; and for the
  16:40 to 16:46 exit the Windows Application log (16:38 to 16:48) holds no Application Error or .NET Runtime event for pilot-node, so it was an
  end from outside, not a crash. That rules a crash out and points at the console or job lead. Ruled out: an update swap and a plain
  stop (both log). Open: a kill-on-close job or a closed console, which the next silent exit names through the record, the
  signal lines and the start-up job check.
- **The watchdog (#1377):** on Windows the logon Run entry is `conhost --headless pilot-node watchdog -- <node options>`, so a node
  that dies outside an update or a restart is back within a minute, as systemd's `Restart=always` does on Linux (a unit needs
  no watchdog). The watchdog keeps no state: it finds the node by what answers on the socket, waits on that process's exit
  handle (never a poll of the node; a one-minute timer only looks at whether the Run entry is still there, so `autostart
  remove` ends it), and when the node ends gives a successor (an update, a restart, `--after`) 30 s to answer on the socket.
  If none does it starts the node again, outside its own job and process group (`CREATE_BREAKAWAY_FROM_JOB`; a job that
  forbids breakaway gets a plain start), and logs the exit code seen in `node-start.log`. Exit code 3 (another node holds the
  socket) does not end it: it asks the socket for 30 s and follows the node that answers (one ask takes at most 5 s), and if none
  does it tries a start again after 30 s, which is not counted as a death. Exit code 4 (the store is a newer node's) is not
  retried and ends the watchdog. Three deaths within 5 min wait 5 min
  before the next start. The restarted node reads `PILOT_WATCHDOG` (`down=<s>;exit=<code>;fast=<n>`, cleared at start so
  its own successors do not inherit it): its run record says "restarted by the watchdog after N s", the "node was down N
  min" card names the gap, and `fast=3` or more rings "The node keeps dying and the watchdog keeps restarting it". A Run
  entry that starts the node with no watchdog is out of date: the setup check says so and Rewrite keeps its options.
  A watchdog that is gone is said too (#2240): where the entry is current, the setup row **Node restarts when it dies** looks for a
  watchdog of this socket in the process table and offers **Start the watchdog** (`setup node watchdog`, the entry's own node
  and options), and the machine's own node on Windows looks every 5 min and, after two looks with none, raises one For you card that
  closes once a watchdog lives or the entry is gone (a `pilot-node` process that cannot be read says nothing).
  The setup row **Crash dumps** (optional, Windows) says in words what it does, and its **Install** button asks Windows once for
  administrator rights, for one elevated script that sets both values: `HKLM\...\LocalDumps\pilot-node.exe`, `DumpFolder`
  `<data>\crash-dumps` and `DumpType` 1. The row is done when the registry reads so afterwards, never because the button was
  pressed. A refused prompt says "Windows was not given permission; nothing was changed"; a script that ran and failed says why (it leaves
  its message in `<data>\crash-dumps-setup.error`). Installed, the row names the folder and offers **Remove**
  (`setup node no-crash-dumps`), which deletes only that key, through the same prompt. While the prompt is up the check itself says
  it is waiting for Windows, so every window and the terminal say the same. "Show the commands" lists the `reg` commands for someone who
  runs them by hand. Only the person's press elevates: the node refuses both keys from the watchtower, an investigator, a flight's
  session, an assistant and a LAN grant, and a node with no interactive desktop offers no button and says why. The install and a
  repo's setup never run it. `NodeWatchdogTests` and `CrashDumpsSetupTests` prove it on fakes; the watchdog's one Integration test kills a sleeping stand-in and sees a new one
  within a minute. The live run (kill pilot-node by hand, see it back and the card) is the controller's.

### Stored records

The store outlives the build that wrote it, so a member added to a stored record is nullable or defaulted (PILOT.md has
the rule). The reader sets every init property from the file, a missing one to null whatever its initialiser says, and
writing that row back is refused (`RespectNullableAnnotations`); that is how beta 1718 stopped every node it reached.

- **The fixtures** are a folder per release under `src/Pilot.Node.Tests/Fixtures/Store/<version>/`, a store written by
  that release's own code. `StoreCompatibilityTests` loads each, replays it into `NodeState`, writes a fresh snapshot,
  starts a second time, and fails naming `Type.Member` for any member null where its type forbids it. Older folders stay
  while a node may still hold such a store.
- **Refreshing them:** `release.yml` runs the writer (`StoreFixtureWriterTests`, skipped unless `PILOT_WRITE_STORE_FIXTURE`
  names a folder) with each release's code and attaches `store-fixture-<version>.zip` to the GitHub release. The PR that
  adds or changes a stored member downloads the latest release's zip (`gh release download v<version> --pattern
  "store-fixture-*.zip"`) and unzips it into `Fixtures/Store/`, so the test reads what the old code stored, never what the
  PR's own branch writes.
- **By hand** (a release before the zip existed, or a beta): a detached worktree of that release's commit, the writer
  (`StoreFixtureWriter.cs`) copied in if it predates it, then `PILOT_WRITE_STORE_FIXTURE=<folder>
  PILOT_STORE_FIXTURE_VERSION=<version>` with `dotnet test src/Pilot.Node.Tests -c Release --filter
  FullyQualifiedName~StoreFixtureWriterTests`. `2.1.1-beta.1711` was written so.
- **A contract bump** (`FileJournal.StoreContract` raised) cannot take its fixture from a release, since none carries the
  new contract yet, and `TheStoreContractIsNoNewerThanTheNewestFixture` fails until one is there. So the bumping PR writes
  one by hand from its own commit, in a folder named `<next version>-contract<n>`; the older release folders keep checking
  that the stores already out there are still read, and the next release's zip replaces the hand-written one.

### A say's resume across an update's handover

A node stop (an update's handover, a restart) must not leave a worker stopped (PIL1543). Three parts:

- **A resume in flight finishes before the handover.** Once a say has begun stopping an idle background session to resume
  it, the stop and the resume run to their end on their own time bounds, not on the caller's token, so the node's shutdown
  does not kill the `claude stop` or `claude --bg --resume` child. The node's stop (`ResumeDrain`) waits until 20 s after it began for the
  resumes still in flight before it exits.
- **A session left stopped mid-resume is the node's interruption, not an end.** The session ledger keeps a mark
  (`SessionLedgerEntry.ResumeMark`: when, the sender and the say's text) from just before the stop until the resume. A node
  that finds a marked session with no process does not judge it ended, so the end of its running job is told to it (which
  resumes it) instead of being settled as `owner ended`.
- **The next node retries the say it cut.** After the tracker's first poll, `InterruptedSayRetry` takes each marked entry
  once. A session with no process is resumed with the recorded say through `SessionMessenger.DoAsync` (so the node's voice
  prefix is added once and the say is logged, as a line saying it retries a say the node's stop cut). The mark is cleared,
  with a line saying why, and nothing is resumed when the session has a process, is wound down, was stopped by a person
  since the mark, or its leg now names another worker (the rule of a say held until a limit's end), or when the say's sender
  retries it itself: only JobRunner's end tell is marked so, since a row left untold is told again by the next node's sweep
  (its early notices, its retell and its outage redo are not, since no one sends them again). Such a mark stays while the
  session owns a job still to be told, so the session is not judged ended before that sweep's tell resumes it.
  A stop during the retry leaves the marks for the next node.

## Install and update

A release is a tag: pushing `v2.0.<n>` on `main` (its `2.0` must be `VersionMajorMinor` in `Directory.Build.props`)
runs `.github/workflows/release.yml`, which publishes all four binaries with native AOT and attaches
`pilot-<version>-<rid>.zip` for win-x64, win-arm64 and linux-x64 to that tag's GitHub Release. Main's pushes build and
test, and publish the beta channel (below); no AOT minutes are spent on them. Each zip carries a `VERSION` marker (`<version> <rid>`, then its files),
which is what makes a folder an **installed release**.

Install one by unzipping it into a folder on `PATH` (`%LOCALAPPDATA%\pilot2\bin` by convention) and running
`pilot-node hooks install` from there. A folder holding a build of one's own (no marker) is moved onto releases with
`pilot update --adopt`.

`pilot-node setup` does the rest for a machine joining the fleet (see *Another machine in the fleet*). Under it,
`pilot-node autostart install -- <node options>` starts the node at logon with those options (none, once the settings
file holds them), and now if none answers
on its socket: a value in the user's `Run` key on Windows (through `conhost --headless`, so no console window), a
systemd user unit on Linux (`Restart=always`; jobs run in scopes of their own, and an update or a settings restart starts no
successor: the node exits and the unit restarts it itself; exit code 3, another node on the socket, is not retried; a unit
that differs from the one the node writes fails the setup check, whose fix `Rewrite` writes it again and reloads systemd). The options are checked by the node's own parser before anything is written.
`autostart show` says what is there, `autostart remove` takes it out. Without it the node runs while something
started it: by hand, or the GUI, whose node listens on its socket only, never on the LAN.

`tests/linux/systemd-jobs.sh` proves the Linux half on a real systemd (WSL Ubuntu will do): `wsl -d Ubuntu -- bash tests/linux/systemd-jobs.sh` from the plane root installs a node as the user unit, starts a job, restarts the node by a setting and by an update from a folder feed, and checks the job lives on with the same start time, is listed running by the new node, ends with its own exit code, and the unit is active. It takes linux-x64 builds from `$PILOT_LINUX_PUBLISH` (see its header for the three `dotnet publish -p:PublishAot=false` lines; AOT does not cross-compile from Windows), works in a scratch folder under `/tmp`, and puts back a `pilot-node` unit it found (the unit name is fixed, and systemd reads only `~/.config/systemd/user`). It enables user lingering when no user bus answers.

An installed node keeps itself on the latest release by `--update-policy`:

| Policy | When a newer release is out |
| --- | --- |
| `auto` (default) | The node installs it at once, jobs running or waiting or not (a job runs detached from the node, and the next node follows it again), and says on a Handled card how many jobs carry on. |
| `ask` | A For-you card, *pilot 2.0.12 is out*, with **Update**. |
| `off` | It does not look. |

`--update-channel` (the Settings page's **Update channel**) says which releases it follows:

| Channel | Follows |
| --- | --- |
| `stable` (default) | The tagged releases, native AOT. |
| `beta` | Main as it moves. Every push to main that builds and passes its tests also publishes a framework-dependent Debug build of each runtime (a minute, no AOT) as the zips of the one `beta` prerelease, replaced each time; its title is their version, the next patch after the latest release tag on an earlier commit than the one built, as a prerelease numbered by the run (`2.0.4-beta.57`). A beta node takes the newer of that and the latest release, so tagging `2.0.4` moves it onto the release, and the next push onto `2.0.5-beta.N`. It needs the .NET 10 runtime with ASP.NET Core's on the machine. Back on stable, a node waits for a release newer than the beta it runs rather than going back. |

A prerelease is never GitHub's latest release, so a stable node never sees the beta. A tag's release run also deletes
the Actions artifacts earlier runs left (the zips that matter are release assets, which Actions storage does not count).

It looks a minute after it starts and every 6 hours (15 minutes on beta), through `gh` (the repo is private, and gh's login reads it).
`pilot node restart [why…]` restarts the node without an install, as a setting does: it starts the same binary as its
successor (`--after <its pid>`) and stops, with the restart's caller and the jobs left (`1 job carries on under the next
node`) on a Handled card and in the answer. It is your-only like an update (a flight's session is refused, an assistant is
sorted by the node's rules), and refused, with nothing stopped, when the node's binary is not `pilot-node` or the
successor does not start.

**Jobs are not waited for; running commands are** (#2126). An update, `pilot node restart` and a setting that restarts
the node wait until the commands running are done, 2 minutes at most, so a `flight create` that is making its worktree
finishes first; the log names what is waited for and, at the limit, what is given up on, and a command that arrives during
the wait is run as usual and waited for inside the same 2 minutes. An update waits after the release is in and before the
successor starts (the successor waits 2 minutes for this node, so that wait must not run out first). A restart answers
at once (`the node restarts for …; once create-flight … is done, 2 minutes at most`) and stops off the reply; a successor
that then does not start is a `restart-failed` card. Not waited for: `finish-leg` (its check is carried to the next node),
`merge` (a waiting one drops its entry with a word), and `update` and `restart-node` themselves. Only one stop is under
way at a time: a second is told `the node is restarting already`.

A setting saved while another stop is under way is applied by that one, or by a restart of its own if that stop does not happen.

**A command the stop cuts off is said so** (#2126). A stopping node gives the commands still running 3 s more, and one that
has begun to resume a session (a `say`, a card's answer that says something) until 20 s after the stop began, as
`ResumeDrain` does. One that ends by then answers with its own result; any other is answered (503) and recorded as
`the node restarted while <verb> <target> ran, so it was cut off: run it again`, one answered "still running" or queued
behind a lock before the stop too. A `finish-leg` whose check rerun is open is told the next node carries the check on, and
a `say` whose resume outlasts the stop that its words still reach the session, so it is not sent twice (a compaction is not
retried by the next node, so it is told to run again).
`pilot status <code>` of a code that is no flight says `there is no flight <code> on <node>` and exits 1.
`pilot update` installs the latest now, whatever the policy; `pilot update --check` only says. An install downloads the
runtime's zip into `update/` beside the binaries, checks it against the SHA-256 GitHub lists, has gh say who built it
(below), unpacks it, runs the staged `pilot-node --version`, then renames each file it replaces (and each of the old
release's the new one lacks) to
`<name>~old-<n>`, a name nothing has: `n` counts up past every aside that exists, and an aside is never deleted to be
reused, since a process (`pilot mcp` in every session, a hook, a worker's CLI) may still hold it. The new file is copied
in, the marker last. The swap is all or nothing: a file that cannot be replaced fails the whole install, every rename is
put back (and the folders it made removed), and the message names the process holding it where Windows' Restart Manager
can tell, else gives the OS's own. The node then starts the new `pilot-node --after <its pid>` with its own arguments
and stops; the new one waits for it and takes the socket. Flights, legs and cards are the store's and carry on, clients
resume their stream, workers, the watchtower and jobs keep running. A GUI or TUI open at the time runs on from its renamed
binary until it is reopened. At every start the node sweeps each aside it finds (`~old`, `~old<n>` of older installs,
`~old-<n>`), deleting those nothing holds any more and leaving the held ones for the start after.

**Who built it** (`ReleaseBuilder`). Both workflows attest the zips they publish (GitHub's artifact attestations), and a
node installs no other: `gh attestation verify` has to say that this very file was built on a GitHub-hosted runner by this
repository's `release.yml` on the tag of its version, or for the beta by its `dotnet.yml` on main, and the node reads those
names in the certificate gh verified. A zip without that is not unpacked, and the card *pilot 2.3.0 could not be installed*
says that it has no valid attestation. It says so too of a gh older than 2.68, which cannot say who built one. When gh gives
no answer for another reason (no network, GitHub or Sigstore down, gh missing or signed out), nothing is installed and no
card is raised: the log gives each reason once, the next look asks again, and `pilot update` by hand answers with it. What this disk already holds is not asked about: the release an update goes back to,
and a folder given by `--release-feed`. A node asks for the two workflow files by name, so renaming one leaves the nodes that
are out there without a build they take.

**Going back** (`UpdateRollback`). An update to a version that cannot start does not stop the node for good. Before the
swap an install keeps the release it replaces, the files its `VERSION` marker lists with the marker, in `previous/` beside
the binaries (the sweep leaves it alone, and the next install replaces it), and writes `update.json` in the data folder:
from, to and the failed starts so far. A build of one's own has no marker, so nothing is kept and it is never rolled back.
The new node counts each start of the `to` version before it builds the host, and deletes the record once the host has
started with the store read. A start that fails with an exception during that trial starts the node once more; the second
failed start in a row, or a start that finds two counted (a crash nothing caught), puts `previous/` back with the same
all-or-nothing swap, starts that node and exits, and the failing release's files are replaced. A store a newer node
wrote is not the new version's fault and rolls nothing back. The restored node rings one card, *pilot 2.0.13 did not start
twice; back on 2.0.12*, with the last error, and auto-update (and `ask`) does not offer that version again; a newer
release, or `pilot update` by hand, still installs. If `previous/` cannot be written the install is refused, since it
would have no way back.

The update code (`Pilot.Node/Updates`: `ReleaseFeed`, `ReleaseBuilder`, `ReleaseInstall`, `UpdatePolicy`) holds no pilot type: it began
as a copy of YtPlayer's self-update and is meant to move to SharpAstro.AppShell once a second app updates itself the
same way. `NodeUpdater` is pilot's use of it.

## Flights

A flight is one issue's work on one repo, coded by the node from the repo's prefix and the issue (`TIA1611`, then
`TIA1611a` to `e` for further flights on it; a code is never given twice on the machine, landed ones included). Its
**plane** is one worktree and one branch, `<repo>/.claude/worktrees/<code>` on `flight/<code>`, made from the repo's
default branch: every leg flies on it in order and it lands as one PR. A session working in a plane's worktree belongs
to its flight, however it was started; a worker's name says it too (`du1-tia1611-parser`, with the machine's
prefix, `--machine` or `PILOT_MACHINE`, else from its name).

A flight's page and its row's panel show its plane (`plane <folder name>`, the same `PlaneLink` as the Repos page), and a click opens the folder in the file manager; a landed flight shows none, and a plane of another node is dim with that node in its tooltip, its menu entries "Open its plane's folder" and "Open its repo's folder" disabled with the same words (**What a click opens**, under The GUI).

| Command | What it does |
| --- | --- |
| `create-flight repo/<path> <item> [title…]` | Codes the flight and makes its plane; `<path>` may be any checkout of the repo, a worktree included. `<item>` is a GitHub issue (`254`, `#254`) or a Shortcut story (`sc-101645` or its `app.shortcut.com/<org>/story/N` URL); see **Trackers**. A repo without `PILOT.md` on origin's default branch, or whose file could not be read, is refused before a plane is made (**A repo without PILOT.md does not fly**). Without a title it takes the item's; the result names the code it made. `--after=<code>` (PIL1853, wire 41) makes it already Held on that flight, of this node (live or archived) or of a reachable peer: it is put in state connected and settled in one write, so no look sees it Flying, and nothing of it starts, not even its planner (the planner stays Queued under the PIL1222 wait) until that flight has landed, when the sweep releases it and starts the planner. An unknown code, or one that waits for the flight whose leg `--unblocks` holds, is refused before a plane is made; a flight that has landed is nothing to wait for. The CLI refuses an older node in words (`AfterFlagWire`), which would take `--after=…` as title words. In maintenance the argument goes on to the node the create is routed to, which looks the flight up as its peer. |
| `plan-flight flight/<code>` | A planner, `<machine>-<flight>-plan`, in the plane: it reads the issue and the code and plans the legs (`plan-leg`), writing no code, then says `planned`. |
| `planned flight/<code> [summary…]` | The planner is done: a For-you card lists the legs, with **Start** on the first. No leg may be named `plan`. |
| `overlap flight/<code> <other> [file=<path>…] <why…>` | The planner found the flight to overlap another, which may fly on a reachable peer (found by its code on the repo's GitHub remote), and names the files both change (`--file`, once per file, as `touches` said them). A pair not asked before is recorded pending on the flight (with the node and the files) and rings one card, titled for the choice the planner leans to (`pick=fold`: `Fold PIL365 into PIL294`, kept on the row as `Pick`; else, and always for a peer's flight, `Connect PIL365 to PIL294`) and the files, `(both change DetachedShell.cs)` (up to four files named, then `and N more`; `PIL294 on DE1` for a peer's flight), whose detail names both flights with their titles, what each choice does and then every shared file (last, as the card cuts its detail at a few rows), and which offers **Fold into <other>**, **Connect to <other>** and **Plan in parallel**, never a "leave it". No fold is offered into a flight of another node. `plan-leg` and `planned` on the flight are refused while it waits, and the planner is told to end its turn (it is started again with the answer). A pair answered already returns the answer, with no card, even when the peer cannot be asked. Refused for an unknown, landed or the same flight. |
| `touches flight/<code> <file…>` | The planner's overlap check across nodes (a read: no lock, changes nothing). Fetches the repo, then compares the files the flight's legs will change with every other flight not landed of the repo on this node (what its plane changes against its base: committed, uncommitted and untracked files, with `flight-changes`'s per-file lines; its pushed branch, else its local branch, when the plane is gone) and on each reachable peer (matched by the repo's GitHub remote; asked with `flight-changes flight/<code>`, which that node answers from its own plane, so a branch not pushed is seen; a peer that refuses the verb, being older, is read by its pushed branch from this clone), and with every open PR (its files through `gh api`, all pages; a PR that is a flight's branch is that flight's line). Answers a line each, folds first, then connects, unknown, parallel: `PIL294 (DE1): connect, both change DetachedShell.cs, JobRunner.cs`. The choice is `OverlapChoice.Judge`, pure: **fold** with at least 2 shared files that are at least half of the smaller side's files, **connect** with any shared file, **parallel** with none. **unknown** (never skipped) for a peer's flight whose node did not answer (and whose branch is then not read), a peer with no grant, a refused grant or no answer within 3 s, and a PR whose files gh would not list. Needs at least one file. |
| `fold flight/<code> <other>` | The answer that the flight is part of the other: recorded, the card closed, the flight's issue added to the other (`FoldedIn`: the number and the flight it came from), the flight retired as `land` does (its planner stopped, its clean plane removed, its code and branch kept) but marked `FoldedInto` the other and with a Handled `folded` card instead of a landed one, and the other's planner started (one already planning it is stopped for it) whose brief names each folded issue and its flight and says to plan its points as legs after the ones it has. The other's PR then closes every folded issue beside its own. Refused into a landed flight, one whose PR is open (it would not close the issue), one of another repo or one of another node (a flight folds only into a flight of its own node: the issue and the PR are that node's to close, so the refusal says to connect or plan in parallel); a plane holding work of its own refuses and changes nothing. |
| `separate flight/<code> <other>` | The answer to plan in parallel (the card's **Plan in parallel**): recorded on the flight (kept over a restart), the card closed, the waiting planner stopped and a fresh one started, whose brief lists the flight's overlap answers (so it connects to the other if it still depends on it). Dismissing the card answers the same way (#2083). On a flight on hold the planner is stopped and the fresh one starts after the release. |
| `connect-overlap flight/<code> <other>` | The answer to connect (the card's **Connect to <other>**): the flight is connected to the other (see `connect`; a refusal, as a cycle, records nothing and leaves the card open), the answer recorded on the flight (kept over a restart), the card closed, the waiting planner stopped and a fresh one started, whose brief says the flight is held until the other has landed (and on which node) and its legs are to be planned for main as it will be then. |
| `connect flight/<code> <other>` | The flight holds until the other has landed (a cycle is refused). The other is a flight of this node, or else one a reachable peer flies (found by its code on the repo's GitHub remote): the flight is then held on a `PeerConnection` (the code and the node, kept over a restart), which the flight page, `status` and the digest name (`waiting for PIL294 on DE1`). The node asks each peer on a cycle (every 60 s, `PeerConnectionWatch`) what it flies: the wait ends, and the flight flies if nothing else holds it, when that node says the flight landed or its PR merged (as GitHub says); a flight folded into another there is waited for as that one. That node's word counts when it is of this one's fleet. For any other the wait ends once GitHub shows the PR of the flight's own branch merged, and until then the wait says so. A node that cannot be asked, or lists no such flight, keeps the flight held and the reason is on the wait (`PIL294 on DE1 (DE1 could not be asked: …)`). A flight that has landed already is nothing to wait for; a peer's flight that waits for this one is refused as a cycle; no node listing the flight refuses the connect (naming any node that could not be asked), except when an overlap answer named the node, where the connect holds with the reason shown. What happens to the flight before it: when it lands the wait is released; when it is folded or moved the wait follows it; when it is withdrawn the waiting flight takes over its waits (A, B, C with B withdrawn leaves C waiting for A) and flies only when none is left, on a Handled `connection-withdrawn` card that says withdrawn and not landed; when it is on hold or has a failed leg the waiting flight keeps waiting and its place line says why (`waiting for PIL5 to land; PIL5 is on hold`, `...; PIL5: leg parser failed`); a peer that lists no such flight keeps it held until a disconnect. |
| Chains (PIL1853) | One flight starts only when the one before it has landed. A chain is made by `flight create <issue> --after <code>` (the flight is born held), by `flight connect`, by the new-flight wizard's order (it creates each pick with `--after`), or from a flight's page or its row menu with **Wait for…**, which opens a search over the flights it may wait for (its own node's and, for another node, the same repo's; not itself, a landed one, one it waits for or one that waits for it) and sends `connect` to the flight's own node. **Wait for…** is offered at the gate and on layover only. A wait is undone with **Remove wait for <code>**. |
| `sync-repos node` | `git fetch -p --all` in each tracked repo, then a fast-forward-only merge of `origin/<default>` into its main checkout. Never a merge commit or a pull. Untracked files do not hold a checkout back (only changes to tracked files do), and a fast-forward git itself refuses, as over an untracked path, is that repo's `failed` with git's whole reason, the paths it names included. A checkout that has tracked changes, is on another branch, diverged from origin or without an origin default is left alone and the outcome says why; a failed fetch or fast-forward is that repo's `failed`. Each git call is cut off after 2 minutes. The result's `made` is one `name<TAB>updated\|current\|skipped\|failed<TAB>detail` line per repo, and the repo status is read afresh after it. The controller's: refused from the watchtower, and from the LAN without a grant. |
| `setup-repo repo/<path, name or owner/name>` | Gets a repo and this machine ready for pilot (see Repo setup below); the result's `made` is one tab-separated `RepoSetupOutcome` line per item (item, `present`, `made`, `skipped` or `failed`, detail). This machine's only, like `setup`: it changes Claude Code's settings. |
| `create-issue repo/<path> <title> [body…]` | A new issue through `gh issue create`; the result's `made` is its number. The controller's, as `sync-repos` is. |
| `ground flight/<code> <why…>` | The owner's hold (#771; `pilot flight ground`, not `flight hold`, which once took a review's holding pattern and is refused since #1271): records who, why and when on the flight (`FlightRow.OnHold`), puts the label `pilot: hold` on its issue so every node sees it from GitHub, and lets go of a merge the flight armed. While it stands the node starts nothing for the flight and takes no outward step (no leg, worker, planner, validator, reviewer, fixer, go-around, base merge, push, PR open or merge), from the node's own press, the sweeps, the watchtower or a card's button alike; a session already running (worker, validator, planner, reviewer) is told at once that the flight is grounded and given ten minutes (`LegWatch.GroundGrace`) to finish the edit it is on and commit it, then the leg watch ends it as `pilot session end` does, its jobs cancelled and the ground's reason in the ledger, and says so on one Handled card (#962). Meanwhile a worker's finish is let through and nothing follows it (the leg is recorded done, the base is not merged into the plane, nothing is pushed and GitHub's auto-merge is not touched; the release's next sweep brings the base in, pushes and starts the review), but a reviewer's or planner's report is refused. A session ended for a ground is wound down for good (no tell resumes it): the release starts afresh what was ended (the leg's worker, from its commits, its validator, the flight's planner or reviewer), and a session released inside the grace is told to carry on. A hold read from the label on GitHub (put from another node, by hand, or while this node was down) means the same: the repo sweep, the start of a leg, plan, validation or review, and a PR open or merge read it, and the merge the flight armed is let go of just as `ground` does. The leg watch leaves it alone too (no restart of a session that took no first turn, no nudge of an idle worker, no resume after a usage limit, no wake when a wait ends), and takes each stall up afresh once it is released. With two live flights on one issue the hold is the flight's own: grounding one leaves its sibling flying (only the `pilot: hold` label holds both). Needs a why; a repeat updates it. Shown as `on hold by <who>: <why>` (`the owner` when it was held from the CLI or the GUI); a hold from the label read from GitHub as `on hold by the label pilot: hold on #<n> (<who>: <why>)`, with who and why from pilot's newest hold comment since the last release, or no parenthesis with no such comment (a hold comment older than a `pilot: off hold` one is spent) ahead of every other stage in `status`, the summary, the digest, the watchtower's brief (which leaves a held flight alone) and the GUI, where the flight's state reads `on hold` (in the held colour, not `flying`) and the row and page offer **Release** (the page says the hold and offers no Plan it, even with no legs); a held flight is counted as on hold and not as flying, once, by the one count by place (`FlightPlaceCounts`, see **Where a flight is**) that the Flights header (an icon and a number for each count, `3 flights  ✈ 1  ⚑ 2`, with the whole line `3 flights · 1 flying · 2 on hold` as every count's tooltip and the ? card's row of marks naming the icons), Home and the Fleet line all read; a flight not held offers **Hold**, asking why. A card about a held flight says so and keeps its choices, which the hold refuses with its words; the release takes the note off the card. |
| `unground flight/<code> [why…]` | Releases the hold, removes the label (unless a sibling flight on the issue is still held by its own row), leaves a sibling flight as it was, and the flight takes its next due step. |
| `withdraw-flight flight/<code> <why…>` | (`pilot flight withdraw`) Ends a mistaken flight that never did any work: its sessions end, its jobs are cancelled, its plane and branch (local, and origin's when it exists) go, and its row and legs leave the live state through the `flightWithdrawn` event, so the code is free again and the flight is neither landed nor archived. Refused, naming what it found, when the flight has landed, has a PR or a merged PR, has commits past its base (in its plane or on origin) or its plane holds changes not committed. The why is required and goes on a Handled card. Two live flights on one issue (a `create --anyway`) raise a For-you card with a `Withdraw <newer>` button; the node and the watchtower never withdraw on their own. Flights that waited for the withdrawn one drop it and take over the waits it had (its connections, peer connections and package waits), fly when none is left, and get a Handled `connection-withdrawn` card. |
| `flight-follow-up flight/<code> <repo> <title> <body> [--package] [--point <key>] [--issue <n>]` | (`pilot follow-up <owner/name> --title … --body … [--package] [--flight <code>]`, PIL1340; `--issue <n>` (PIL1783, wire 36) ties an issue that already exists there, opens none and takes title and body as optional: the title is `--title` else read from the issue at the located clone, and an older node is refused by the CLI since it would ignore it and open a second issue; a tie on an issue the flight already recorded with no point records `--point` on that row, a repeat by title with `--point` does the same, and a row holding another point is left as it is, the answer naming that point and that naming the issue in this point's answer links it at the merge, pilot #1963) A follow-up in another repo that the flight cannot make in its own: the issue is opened in that repo's clone (beside this flight's, else the clone under a repo root whose origin is that owner/name, `RepoCatalog.Locate`; labelled `framework`; refused saying it is not cloned on this machine and where it looked), its body naming the flight, its issue and its PR. It is recorded on the flight's row (`FlightRow.RepoFollowUps`: repo, issue, title, whether the change is needed as a package, the flight made for it and on which node, when) as soon as the issue exists, listed in `pilot status <code>` and under `### Follow-ups in other repos` in the PR body, on opening and in an open PR's body when recorded later (an edit gh refuses is said on stderr, never a refusal of the record). A repo without `PILOT.md` on origin's default branch gets a plain issue: no `framework` label and no flight, with `--package` holding nothing, and the answer says why; a file that could not be read records nothing and files nothing (**A repo without PILOT.md does not fly**). The flight's own repo (its GitHub remote or its folder name) is refused with the words that a same-repo finding is done in the flight itself; a landed flight is refused; a second call with the same repo and title answers with the issue already recorded and files nothing. `--package` says this flight waits for the other repo's release of the change as a published package (PIL1552): the follow-up's flight is made when it is recorded, and this flight is connected to it as its consumer, so the existing land, `PackageWait` and pin path holds this flight until the package is on nuget.org and bumps its pin; without it the follow-up's flight is made at the landing. `StoreContract` 14, wire 31. **At the record, for `--package`** (PIL1552) the same steps below make the follow-up's flight at once (a flight already on the issue, here or on a peer, is recorded, never doubled; a repo not cloned here or an issue with another node's label goes to a fleet node), with the create, GitHub and the peers asked with the lock let go, and the filing flight is connected to it (a connection here, so it is Held; a `PeerConnection` for a peer's flight); a failure is on the row (`Problem`) and stderr, never refuses the record, and `ensure-follow-ups` and the follow-up sweep make it while the flight flies. **At the landing** (`FlightCommander.FollowUpFlights.cs`, PIL1340) each follow-up without `--package` that has no flight gets one, with no one touching it. A follow-up whose repo is cloned beside the flight's, with no other node's label on its issue, is created through the node's own create-flight on its issue before the landing reads its consumers, and connected to the landing flight, so the release and `PackageWait` path that covers any connected flight covers it (a wait only for a package its projects name, as `ConsumesAsync` reads them, `--package` or not). A follow-up whose repo is not cloned here or whose issue carries another node's label is created after the landing on a fleet node that holds the repo (as a maintenance reroute is), recorded with that node's name. The `follow-up-package` card kind is no longer raised (its text stays for stored cards). A flight already on the issue (here or on a peer) is recorded, never doubled. The flight's code is commented on the follow-up issue. Every failure is said on stderr and on the row (`CrossRepoFollowUp.Problem`), never refuses or undoes the land; `FlightCommander.EnsureFollowUpFlightsAsync` (for the sweep) retries the ones still without a flight (every one once landed, a `--package` one while the flight flies). The follow-up sweep runs that step each cycle for every landed flight with a follow-up left without a flight, and for a flying one with a `--package` follow-up left without a flight, or with a flight its filing flight failed to connect to (no card: the row says what went wrong). For a landed flight it raises one For-you card (`landed-follow-up-no-flight`) naming each repo and issue, with a choice of the `ensure-follow-ups` verb (offered while the flight has landed and one is left, or while a `--package` one is left); the card closes once each has a flight, and such a flight is not archived. A review point deferred to another repo (`DeferredRoutes` OtherRepo) is recorded as one of the flight's follow-ups too. Worker and reviewer briefs say to use `pilot follow-up`, never plain `gh issue create`, for work in another repo, and what `--package` means (that repo's flight at once, this flight held for its release, its next leg bumping the pin) against without it (the flight made at the landing); the worker brief also names a leg whose check cannot pass until a dependency changes and releases (`follow-up <owner/name> --package`, then `leg finish failed` naming the issue), and the unrelated-failure rule points away from `gh issue create` for that case; the planner brief says work needed in another repo is never a step of a leg: record it with `follow-up --package` before the first leg plan (the node holds the flight), then lay the legs, the first bumping the pin (PIL401). |
| `land flight/<code>` | Its work is in: the worktree goes when clean (never with changes not committed, nor with a commit on no remote and not in its base), the branch and code stay, and flights waiting for it are cleared. |

**Trackers (#254).** A flight's work item is a GitHub issue or a Shortcut story, and the flight records which. The code
is the repo prefix and the number (`BUL101645` for story 101645), with the same `a` to `e` suffixes. A Shortcut flight's
branch is `flight/bul101645-sc-101645` and its PR title or body carries `sc-101645`, so Shortcut's GitHub integration
links the card; the body has no `Closes #`, and landing never tries to close the card. Every brief reads a Shortcut
flight's story, not `gh issue view`: through the Shortcut MCP tool `stories-get-by-id` when the session has it, else
`curl` against the REST API with the token. A flight made before trackers existed reads as GitHub. Folding a flight into
one on another tracker is refused; overlap works across trackers.
- **The Shortcut token** reads a story's title when `create-flight` is given none. It is the `SHORTCUT_API_TOKEN`
  variable, which wins, else the node's `shortcut-token` setting. With neither, and no title given, the create is refused
  naming what is missing. Settings and the setup checklist show only whether it is present, never the token.
- **A bare number** means the repo's tracker default (`repo-trackers`, under Settings), GitHub for a repo with none.
  `#254` is always a GitHub issue and `sc-N` always a story. The new-flight wizard lists a repo's GitHub issues, so it
  always sends `#N`.
- **Other repo roots and default branches.** `repo-roots` takes several folders (`pilot settings set repo-roots
  C:\src\sharpastro C:\src\drawboard`), and the wizard and `repos` list the clones under each. A plane is cut from the
  remote's default branch as `origin/HEAD` says it, so a repo whose default is `develop` flies from `origin/develop`
  and its PR goes there; `main` is only the guess when `origin/HEAD` cannot be set.

**The planner looks first.** Before it plans a leg, a planner's brief has it read the issue and the code, list the files its
legs will change, and run `pilot flight touches <code> <file…>` with them. That compares them with every flight not landed
on this node and on each reachable node and with every open PR (see `touches` above), and answers a line each with the
shared files and a choice. A real overlap is the same files or the same area of the issue: one flight would redo or fight the other.
- **fold** (a large share of the files), when it is the same goal: the planner runs
  `pilot flight overlap <code> <other> --pick fold --file <shared file>… <why>` and ends its turn. One card, titled for the
  pick it carries (`Fold PIL365 into PIL294 (both change DetachedShell.cs)`; without `--pick`, or with `--pick connect`, `Connect
  PIL365 to PIL294 (both change DetachedShell.cs)`; kept on the flight's overlap row), both flights and every shared file in its
  detail, asks the controller to **Fold into** the other, **Connect to** it or **Plan in parallel**; the answer is kept per pair
  (so it is never asked twice), and the flight's leg planning waits meanwhile. A flight of another node is never titled Fold,
  whatever the pick. When the goal is another, the line is a connect.
- **Fold** puts the flight's issue into the other flight: the other's planner plans its points as more legs after its own,
  its PR closes both issues, and the asking flight is retired with nothing of its own, marked as folded into the other. Only
  into a flight of this node; across nodes it is refused with the reason, and the card offers none.
- **Connect to** records the answer, connects the flight to the other (`connect-overlap`; the other may fly on another node)
  and starts a fresh planner told the flight is held until the other has landed; its legs are planned for main as it will be
  then. A peer that cannot be asked at that moment keeps the flight held, with the reason shown, until it answers.
- **Plan in parallel** starts a fresh planner told the answer. It connects (`pilot flight connect`, which holds the
  flight until the other has landed; its legs can still be planned and `planned` said while held) only on a real
  dependency, the two still changing the same files or this one needing the other's change, and says which and why in its
  planned summary. Otherwise it connects nothing.
- **While the card is open the flight holds no repo**, so the flight it overlaps flies meanwhile; the answer starts the
  fresh planner in its turn, through admission. **Dismissing the card means plan in parallel** (#2083): the next sweep
  answers the row, stops the waiting planner and starts the fresh one, told the card was dismissed. On a flight on hold,
  a plan-in-parallel answer stops the planner at once and starts the fresh one only after the release.
- **connect** (some files shared): `pilot flight connect <code> <other>`, so the flight branches off main after the other
  has landed, a flight of this node or of a reachable one (it is then held until that node says it landed); or, when the shared
  files are touched only in passing, it plans beside it and says so.
- **A line for an open PR** is no flight to fold into or connect to, so the planner plans as usual and names that PR and the
  shared files in its planned summary. An **unknown** line is said in the planned summary too: it is not "no overlap".
- **An open PR that holds the whole fix** (#2167) is waited for, not written a second time: the planner runs
  `pilot flight nothing-to-plan <code> --pr <n> --commit <sha> <evidence>` and ends its turn. The flight then waits for that
  PR with no card, no ring and no planner, holds no repo, stays so over a restart, and `pilot status` says
  `its planner found the whole fix in the open PR #n (commit): it waits for the merge`. Saying the same PR again changes
  nothing; another PR replaces the wait, and a nothing-to-plan card of the flight is closed by it. A PR that closed without
  merging, one without the commit, one merged into a branch that is not the flight's base and one GitHub cannot read are
  refused, changing nothing. Recording the wait also drops a planner queued or held for the flight, and stops one still
  being started. A PR already merged with the
  fix goes on as the plain command, the merge added to the evidence.
  The node ends the wait by itself. It reads the PR at most once in 5 minutes (at once after a restart) and concludes
  nothing when GitHub does not answer; a flight on hold is not looked at. Merged with the fix, the nothing-to-plan card
  rings with the PR, its merge commit and the time as evidence; the close choice is left out when the issue is closed
  already. The node withdraws no flight and closes no issue. Closed unmerged, merged without the named commit or merged
  into another branch, a fresh planner is started and told why; a plan asked for by hand during the wait tells it who
  asked. An issue the
  awaited PR closed holds no flight (the card says it); any other closer holds the flight as it does without a wait.
- **parallel**, or no lines: it plans and says `planned` as always, and no overlap card appears.

**Nothing is left behind.** A flight's work reaches main or is said, never kept where nobody looks: a leg finishes as
done only with every change committed (its worker's brief says so, and the node refuses a dirty plane); a merge is
refused while the plane holds commits past the reviewed head, so a late commit cannot miss the PR; landing by hand is
refused while the plane holds a commit on no remote and not in its base (compared by patch, so rebase-merged work
counts as in); a flight whose PR was merged on GitHub with something left out does not land but rings with it. Before
any of that, a session ending its turn in a plane with files not committed is sent back to commit real work, revert a tracked scratch edit, or delete an untracked scratch file it made (the Stop gate,
under Hooks). Once
landed, the plane's worktree is removed and its branch kept. PRs are merged by rebase unless the node's `merge-method`
says otherwise, so every commit's subject, which a repo's docs may cite, reaches main.

**A folder Windows holds open** (a review's worktree, a landed plane, a cached clone) does not keep its review or flight
open with a card retried every sweep. It goes in the removal queue, `pending-removals.json` in the node's data folder
(path, what it belonged to, when queued, why, starts tried), and the review or landing finishes anyway with a Handled
line. The queue is tried once at the node's start, before anything touches those paths, and again when no session has
been working for an hour (at most once an hour); the PR review sweep never tries it. A folder queued for more than a day,
or that has outlasted more than 3 starts, rings once on a For-you card (kind `removal-held`, subject the node) listing
each such folder with its owner, when it was queued, its starts and the process holding it (Restart Manager over the
files under it, else `handle.exe` when on PATH, else "holder unknown"). The card is kept, not raised again, while such
folders stand, and closes when none is left. A new pin at a held queued path is made beside it.

**A create-flight cut off by a restart or a crash** leaves nothing behind (#2126). Before it asks git for the plane, and only
when neither the folder nor the branch is there yet, the create writes a note in `pending-creates.json` in the data folder:
the code, repo, folder, branch, the commit the branch is made from, when, and the whole command. The note is dropped once
the flight is written. The next start reads the notes in the background while holding the create lock (a create sent early
waits its turn): a note whose flight exists is dropped; otherwise the noted folder is removed (unlocked first; git's entry
must be on the noted branch), git's record of it too, and the branch when it has no commit past the noted one, and a For-you
card (kind `create-cut-off`) says what was removed or kept and offers the same create again. A create on that item that makes
a flight closes the card. A part still held keeps its note, to be tried at the next start and before the next create of
that code. A create whose git fails or runs past its budget in a live node is cleared at once, with no card. A flight
received or adopted from another node writes no note.

### A repo without PILOT.md does not fly

A repo flies only when the base a plane would be cut from, origin's default branch, holds a committed `PILOT.md` (pilot
#2089). A file in the checkout alone does not count. `pilot repo setup` writes a starter there, and the repo flies once it
is on the default branch through a PR. There are two refusals, and neither makes anything:

- **Missing:** `the repo has no PILOT.md on <base>, so it does not fly; run pilot repo setup there and commit the file
  through a PR`.
- **Unread** (git could not say, tried twice): `PILOT.md could not be read (<why>), so nothing was made; try again`. A read
  that failed is never taken for a missing file.

`create-flight`, `receive-flight` and `adopt-flight` ask first. So does a design build before it mints a design id or files
an issue, and planning an idea makes its flight before it writes anything, so a refused idea stays in Ideas with no
milestone made. A failure investigation in such a repo files its issue with no Priority, asks for no flight and says why on
its card. The follow-up sweep rings nobody for a flight there and closes an open ring. A flight already in the air still
flies and merges. A follow-up that would have flown there is a plain issue instead: no `pilot: follow-up` or `framework`
label, no flight made then or at the landing, and `--package` holds nothing. A review's deferred points are filed that way
and the merge goes on; an unread file holds the merge, as any failed filing does. `pilot repo setup` still writes to the
repo, and the labels the node reads are made there.

The rule is about flights. It does not close such a repo to pilot, which still writes to it for other work that a person
asked for, or turned on. None of that makes a flight. Among those writes:

- **A design made in the repo** still gets its design issue and the issue's label when its repo id is minted, both as the
  design is made and by the design sweep. The check before a design build only keeps the build itself from minting.
- **Linking a design to an issue** of the repo adds the design label to that issue, and **editing a design** kept there
  adds the editing label and the node's label. Pilot makes a label that the repo does not have.
- **A hand PR review** (`pilot review pr`, or the automatic review of open PRs where the repo has it on) posts its review,
  sets the `pilot/review` commit status on the head it read and sets a `pilot:` label on the PR, making the label when the
  repo has none.
- **Noting an idea** (`pilot idea`) opens an issue in the `Ideas` milestone, and makes the milestone when the repo has none.
- **A flight already in the air** is written to as any flight is, with its labels, status and PR. One whose issue carries
  the `pilot: human verification` label also files its reviewer's checks as issues, and makes their milestone when the
  repo has none.

### Where a flight is

One function, `FlightPlaces.Of` (`Pilot.Contracts`), says where a flight is, and every surface (`pilot status`, the digest, the watchtower's briefs, the Flights page, the map, Home and the Fleet line) takes its words from it (#1891). A flight whose legs none flies is never *flying*.

| Where the flight is | The word |
| --- | --- |
| A leg of it is flying | Flying |
| Its review is running | In review |
| No leg has flown yet | At the gate |
| Some legs have flown and some are still to fly | Layover |
| Every leg is done and it waits for its PR, its review or its merge | Circling |
| The owner's hold is on it | On hold |

Landed and moved flights keep their own words (`landed`, `moved to DE1`). Each word carries what is next, what it waits for and since when. The counts say the same words, zero counts left out: `2 flying · 3 at the gate · 1 on layover`.

### Placement: node labels, taints and a flight's needs (#255)

A node says what it has with **labels** and what it keeps flights away with **taints**; a flight says what it **needs**. A flight is made on a node that has what it needs.

- **Labels** are `key=value` (`gpu=rtx4090`, `data/star-removal=C:/temp/e2`, `os=windows`; a bare `key` is allowed). Keys take letters, digits and `. _ - /`. `pilot node label <node> key=value` sets one and `key-` removes it.
- **Taints** are `key[=value]:NoSchedule` (`gpu-training=true:NoSchedule`); only `NoSchedule` exists. `pilot node taint <node> key[=value]:NoSchedule` sets one and `key-` removes it.
- Both are kept in the node's settings file, in force at once with no restart, and said by the node to every client and peer. `pilot nodes` lists them and the Fleet page shows them on a line each under the node's row, across its columns, so a narrow window that drops the account column still shows them (a long list ends in an ellipsis, the whole on hover).
- **Needs** are `key` or `key=value` (the value compared ignoring case). A need is met by a label of its key (and value) or by a taint of its key. `pilot flight create <issue> --needs key[=value]` (repeatable) gives them; with no `--needs` the repo's org custom property `pilot-needs` (`gpu,data/star-removal`) and the issue's `pilot needs: <need>` labels give them.
- **A need that could not be read is said:** when GitHub does not answer for `pilot-needs` (its answer is kept a minute as unknown) or a need does not parse, the flight is made without it, and every create it touches says so: a `note:` line in the reply of `pilot flight create`, and a For-you card on the flight (`needs-unread`) saying to move it to a node that has what it needs.
- `--on <node>` places the flight on that node by name, whatever its taints. Without it the flight goes to a node that meets the needs.
- **The receiver judges for itself:** a create another node routed carries the needs, and `--on` only when the person gave it. The receiver judges it as one made on it: its own labels and taints against the needs, its taints tolerated over only by an `--on` naming it (what the sender saw of it, and the `--placed-by` provenance, take it over nothing), and it never routes it again.
- **A taint is tolerated** by a flight whose needs name the taint's key: a flight that does not need `gpu-training` is never placed on a node tainted `gpu-training`, and one that does need it may be.
- **The refusal:** no node meeting the needs is a refusal that names the missing label (`no label data/star-removal`) or the taint (`tainted gpu-training=true (NoSchedule)`), each node with its own reason. It leads with `no node has data/star-removal` only when every node lacks it, and with `no willing node has data/star-removal` when a node that may have it did not take it for a reason of its own (in maintenance, not willing, tainted, unreachable). Moves say the same.
- **Moves honour needs:** `pilot flight move <code> [<node>]` and every automatic move (the maintenance sweep, a reboot's) go only to a node that meets the flight's needs and whose taints it tolerates, and the receiver checks its own labels and records the placement.
- **Provenance:** the flight row records where it was placed and why (`FlightPlacement`), and the Flights page, the flight's page, Home and `pilot status` say it in one line: `placed on DE1: needs data/star-removal`, with where it came from when it moved: `placed on DE1: needs data/star-removal; moved from SE1 after leg parser`.
- **Briefs:** the worker, validator and planner of a placed flight are told the node, the needs and the values of the labels they read on this machine, so a path a need names is looked for here, never on another node. A flight with no placement gets no such section.

### Your order inside a level

Admission, `flight-order` and the queue every client shows (`pilot status`, Home, the Planned list) go by one order, `QueueOrder.Of`, taken over every flight that is not landed. Levels come most urgent first (Urgent, High, Medium, unset, Low). Inside a level the flights you gave no place follow the rules: the ones more flights wait for first (directly or through others), then those whose only step left is their review, then age, then code. A flight goes no later than the best placed flight that waits for it, across levels too: it then goes at that flight's level, stands in that band of the Planned list and says why (`goes before PIL261, which waits for it`). A peer's flight that waits for one of this node's counts the same way (`AdmissionRow.PeerWaiters`).

`flight-order flight/<code> <urgent|high|medium|low|none> [before|after <code>]` (`pilot flight order <code> <level> [--before <code> | --after <code>]`, pilot #260) puts a flight at a level, writing the issue's Priority field as `flight-priority` does when the level changes, and before or after another flight of this node at that level, or first in the level with none named. Only the flight named has a place (`QueuePlace.Given`), and it keeps it when others are ordered later; every other flight of the level keeps following the rules as they change. The node does number every not-landed flight of the level (`FlightRow.QueuePlace`: the level and a rank, 0 first), but a rank that is not given only records which flights stood ahead of the given ones and which behind. A given flight goes where the most unplaced flights of its own node, level and repo stay on their side of it (of places that are as good, the last one right behind a flight numbered ahead of it that still has one numbered behind it after it, else the first), before any rule about dependents or review: one of them that moves alone, say a flight whose review asks for changes, does not take the given flight along. So a flight numbered behind it, or never numbered (made since, or moved into the level), gets ahead of the given flight only where the rules now sort it before one numbered ahead that the given flight stays behind. A place counts only while the flight's level is still the one it was made at, so a level set any other way stops it counting: `flight-priority` (the picker) clears it, and a level GitHub or the label changes leaves it asleep, counting again only if the level returns to the one it was made at. The call is refused, with nothing written, for a landed flight, for a neighbour that is the flight itself, is not on this node, has landed or is at another level, and for a place the order could not hold: behind a flight that waits for this one, ahead of one it waits for (with no neighbour, one that would go ahead of it at that level; a wait for a flight that goes at a more urgent level is no bar), or before a neighbour that another flight's wait would still bring ahead of it. A peer's flight counts only where the node holds it, which is where it waits for one of this node's, directly or through others: a wait that runs through such a flight bars a place like any other, while a peer's flight that this one only waits for bars none, and goes ahead of it all the same. The Planned list asks the same question over the same flights before it sends a drop or a move. When a third flight that waits for it brings it earlier than the place asked for, the reply says so, and a reply that says it is first names the flight actually behind it. The job queue is not affected: it goes by level alone.

A repo's waiting flights are ordered by that repo's own flights (#2255): each repo has its own line inside a level, so a given place holds there however many flights of other repos are numbered ahead of it, and a repo's turn, `pilot status` and the Planned list go by that line. With no wait between two repos, one repo's flights come out in the order they would have alone. A flight of another repo still decides these things: a flight it waits for goes before it, and no flight goes later than one that waits for it; one at a more urgent level still lifts what it waits for to that level; its flights still count among the dependents that order the unplaced ones; and the list of a whole level still interleaves the repos, which decides who asks for an Opus slot first. Inside one level, though, another repo's wait carries no flight past a given flight of its own repo, unless that given flight itself waits, directly or through others, for a flight still on its way out: there the wait wins over the given place. What changed across repos: a given flight keeps the place it has over the whole level, and a flight that must stay behind it goes right behind it, where before other repos' flights could push it back. The flights its own repo's line puts ahead of it come out in front of it. `flight-order` with `before` or `after` a flight of another repo is refused when the lines cannot give that side, and the refusal names the flight that keeps it back.

A review's fix goes before all of this: with one-flight-per-repo on, the flight keeps the repo's turn from a verdict that owes a fix until the fix's worker has started, ahead of a given place and of a more urgent level, though not ahead of a `pilot: priority` flight (#2134, see "A review's fix keeps the repo's turn").

Places stored before `Given` carry no mark, and were mostly made by renumbering a whole level. On starting, a node counts such a place as given only when the flight's newest priority decision in `decisions.jsonl` is a direct `flight-order` call (`Order at <level>`) at the place's level; every other one follows the rules. The mark is made in memory and written with the flight's next change.

### The window's choice: In play, Planned or Everything

One bar in the header of the Home, Sessions, Flights and Background tasks pages chooses what the window lists (#1894). It is one choice for the whole window, kept in the GUI's `gui.json` as a word (`in-play`, `planned`, `everything`); an older file's `inPlay` true or false reads as In play or Everything, and an unknown value as In play.

- **In play** (the default) is what has left the gate: a flight in any place but At the gate, and one At the gate whose planner (or any session) is working. Landed and moved flights are done and are in neither list. For jobs it is the running ones and what finished in the last 10 minutes; for sessions the working, waiting and idle ones.
- **Planned** is what waits: the flights At the gate with no session working on them, in the order admission takes them (see "Your order inside a level"), each with what it waits for (`FlightPlaces`, `FlightPlaceCounts`: the number on the segment, `Planned 48`, is the one count by place, so the bar and the rows agree). In the list with no column sort the rows are banded by level in admission's order (Urgent, High, Medium, No priority, Low), each band under a header with the level's name and count, and inside a band in that same order. A flight brought forward by one that waits for it stands in that one's band and says why. A row's menu offers **Move up** and **Move down** inside its band: each sends `flight-order <level> before|after <neighbour>` to the flight's own node, is dead with its reason at the band's end for that node, for a flight brought forward into another level's band (a move there would set its priority), past a flight that waits for it or that it waits for, wherever else `flight-order` would refuse the place, for a stale row or while a move of the flight is pending, and is absent in a window that cannot command; a refusal is said and the row stays where the node put it. A flight can also be dragged to its place: each draggable row (not stale, on a node this window commands) has a grip (≡) at its start; while it is dragged an insertion line shows at the gap under the pointer and a row under the table header says what dropping does (`Drop: High, after PIL261`), and the drop sends one `flight-order` to the flight's node with the level of the band it lands in and before or after the nearest flight of its own node there (the level alone when the band has none); a landed flight a jump keeps in the list has no grip and no move, and is never the neighbour; a drop `flight-order` would refuse, or one that leaves a brought-forward flight in the band it stands in, is said as refused in that row and sends nothing, a drop on its own place or outside the list sends nothing, and a pointer near the list's edge scrolls it. The row stays where the node put it until its read moves it. In play, Everything, a column sort, the grid and the map show no band, and the keyboard cursor steps over the headers. For jobs it is the queued ones. No session is planned, so the Sessions page offers only In play and Everything; with the window's choice on Planned it shows what In play shows and lights In play, and the choice stands for the other pages. A click on that lit In play changes nothing (the bar acts only on a segment that is not chosen): Everything, or a page that has Planned, changes the choice. The Cards panel has no bar and folds as under In play.
- **Everything** is all of it, the done too.

One flight in each place is listed under exactly one of In play and Planned, or neither once it is done. The node's in-play snapshot (`SnapshotScopes.InPlay`) carries every flight not landed and every queued job, so Planned shows them at once. An open card of a planned flight stays on the Cards page under every choice. A page left empty by the choice says what is true (`Nothing is in play; 48 flights are planned`) and links to the other choice.

### Legs

A flight's legs fly in their order on its plane, one at a time, each by a fresh background worker named
`<machine>-<flight>-<leg>` and briefed from the leg: its goal, checklist and Done-when, the legs before it, and the
house rules (work in the plane, commit, never push). A leg is done only with every step ticked and its `check`, rerun
by the node in the plane, passing. A go-around stops the worker and starts a fresh one told why and what the plane
holds (its commits and diff), never the last worker's conversation. A worker's row is measured against its leg's
budget.

**Go-around cap.** A leg's go-arounds are capped whatever their reason (a failed check, a conflict, red CI, a review): 5 by
default, set with `pilot set node max-go-arounds <n>` (1 to 50, in force at once). Each round's reason and sender is kept on the
leg (`GoAroundReasons`). Past the cap the watchtower and the node's own sends (the lookout of legs, the open-conflict send) are
refused with the count and the cap, and a Ring `go-around-cap` card on the leg lists what each round said, with **Go around**
and **Accept** (the leg as it stands: a failed leg is marked done anyway, a flying one stopped and marked done, a done one kept)
that only the person may press. A person's own go-around passes the cap. The review's own cap (`MaxReviewGoArounds`, 8 rounds
on its findings) is the runaway guard; a review that makes progress goes on past three rounds, and one that stops making
progress is held earlier (`ReviewConvergence`). A leg's go-arounds are still capped by `max-go-arounds` (default 5, whatever the reason), so at the default settings a converging review ends at the sixth round with a `go-around-cap` card (the person's) before the runaway guard can fire.

**A stale leg** is one with more than 2 go-arounds, or more than 6 h flown. The time flown is the sum of its rounds: each
one from a worker's start to the moment the leg left flying (or started afresh), and the current one up to now. Time the
leg was done, in review, held or planned does not count, nor does time the machine slept within a round, nor time the
flight was grounded (recorded on the leg at the release, `Grounded`). A leg whose worker ended or stalled stays flying
until someone restarts it, so that wait does count. The rounds are kept on the leg (`Rounds`); a leg planned again starts
with none. The `leg-stale` card, the digest and the stale lines all read the same sum.

**A go-around that touches none of the files its findings name is not pushed** (a file counts as named by its path or by its name, by a type the Blocking section names in backticks, or by the test file `<Name>Tests` of either). A review round with changes counts towards the loop's 8-round runaway guard; the loop is otherwise held only when it stops making progress (`ReviewConvergence`). When the last leg finishes a go-around on that round's findings, the node lists the files the leg's own commits changed since the round's head (first-parent, no merges, so a base merge does not count). If the Blocking findings name files and none was changed (nor a type or test file as above), the finish is refused before any base merge, check rerun or push: the leg stays flying, no reviewer starts and the round count is unchanged. The refusal names the files and quotes the Blocking items. Finishing again at the same head with a report saying why no named file needs a change goes through, and a Handled card quotes that report. A round whose findings name no file, a first review and a leg that is not a review go-around are never gated, and a failed leg's self-finish applies the same rule.

**A stale sibling is said before the leg starts.** A repo's `UseLocal*` properties (pilot's one `UseLocalSiblings`) compile against the sibling clones
beside it (`../DIR.Lib`) whatever state they are in, so a clone behind its origin fails a leg's check with errors that
look like the leg's own. Before `start-leg` the node reads the plane's `Directory.Build.props`, `.targets` and `.csproj`
files for `UseLocal*` properties and the siblings their `Exists()` probes name (a probe of the repo's own files or a
package folder names none), fetches each clone that is there (quietly, 20 seconds at most, the siblings at once) and
counts its commits behind its upstream. The node pulls a behind sibling itself (a fast-forward; untracked files do not stop it)
and leaves a Handled `sibling-pulled` card. The For-you card, `sibling-behind`, comes only when it could not: the
clone has tracked changes, is on another branch, has diverged, or git refused the fast-forward. It says each
sibling, how far behind, why it was not pulled (git's own reason when git refused) and the `git -C <path> pull --ff-only` to run. The leg starts regardless, and a sibling that
cannot be asked (no upstream, no network) is left out. Each sibling is asked at most once in five minutes, so legs
started in a row cost one fetch; the card closes when the leg is done or goes around.

**A later leg is checked GO or NO-GO before it starts.** The route and Done-whens are planned up front, so by the time
a leg's turn comes the earlier legs may have changed what its brief assumes. When a leg that has earlier legs is
started (by the node itself, or by `start-leg`), the node first starts a short validator session in the plane, on the
worker model at `low` effort, with a ceiling of a few minutes and about thirty tool calls. It reads only: it checks at
most five facts the leg rests on (files, types, verbs, tests it names) against the tree the earlier legs left, and
changes nothing. A first leg is never validated, and neither is one started with `anyway`. The validator answers with
`pilot leg validate go|no-go "<report>"` from the plane, which knows the leg by its pending validation (the CLI, and the
MCP server's `leg_validate`). **GO** starts the leg's worker as before, through the same `StartGate`, so a spent 5-hour
window holds the start and the sweep starts it once the window resets. **NO-GO** keeps the leg planned and rings with
the stale facts, each with the command that showed it, offering **Correct <leg>** first (`plan-flight` with `correct=<leg>`: the planner is told to correct that one leg, with its brief and the report, by planning it again under its name or with `--replaces`, never remove then plan, #1839), then **Remove the leg** and **Plan the flight again**. The sweep waits on a leg that is pending or
no-go, and planning the leg again validates it afresh. A validator that never shows up, fails, or stops without its answer
is watched as a reviewer is: it rings (`validation-stalled`) with **Go anyway** and **Remove leg**, so no leg waits on
an answer that is not coming.

| Command | What it does |
| --- | --- |
| `plan-leg flight/<code> name=… goal=… done-when=… [check=…] [ci-differs=…] [whole-suite=…] [replaces=<old>] [budget=…] [model=…] [effort=…] [item=…]…` | A leg at the end of the order, or a planned one rewritten in place (the same `name` planned again). `replaces=<old>` puts the new leg at the planned leg `<old>`'s order and takes `<old>` out in the same command (refused for no such leg, a leg not planned, or a new name that is another leg), closing the old leg's cards, closing its sub-task, and raising a Handled `leg-replaced` card; the leg count does not grow, so no leg-cap card. Correcting a planned leg is this or a replan, never `remove-leg` then `plan-leg`: in that gap the node lays the flight (#1839). A `check` running `dotnet build`/`dotnet test` without the `-c` the repo's `.github/workflows` build with (Release, in SharpAstro repos) is refused, naming the workflow, unless `ci-differs` says why it cannot match CI; the reason is kept in the Done-when. A `check` running `dotnet test` with no `--filter` (the whole suite, which is CI's on the PR) is refused, with a filter suggested from `git diff <base>...HEAD`, unless `whole-suite` says why; that reason is kept in the Done-when too. With a filtered check, or none, `whole-suite` is kept in the Done-when as well, under its own wording: the check stays filtered and only the leg's own runs may take the whole suite. A step naming `--whole-suite` on a leg without it is refused, since its worker's run would be. |
| `remove-leg flight/<code>/<leg> [why…]` | Takes a planned leg out of the flight; refused, with the leg's state, for one flying, done or failed. |
| `start-leg flight/<code>/<leg>` | Its worker: `claude --bg -w <plane> -n <name> --permission-mode auto` from the repo's main checkout (a plane git made is not a trusted folder of its own; `-w` enters it under the repo's trust). |
| `validate-leg flight/<code>/<leg> go\|no-go [report…]` | A validator's answer: go starts the leg's worker; no-go keeps the leg planned and rings. |
| `check flight/<code>/<leg> <n or text> [undo]` | Ticks a step. |
| `finish-leg flight/<code>/<leg> done\|failed [report…]` | Done reruns the check; a failing one leaves the leg flying with the output in its report. A name term of the check that matches no test and that a commit of the base in the plane removed is first replaced by the classes that gained its tests in that commit, each test followed through later moves and renames to the class the base has it in now, else dropped (a segment left with no name term runs the project's invariant tests, else builds it), and the done report names the term and the commit (#2288); a term no base commit removed, one the project at the merge base still matches, or one whose tests cannot be followed to the base (moved on more than five times) stays and fails the check as above. A segment the node adds for the tests a change reaches starts with `Category=Invariant\|Category=AddedByReach` (no test has the second category), which tells its classes from the ones a check was planned with; a check planned as `((FullyQualifiedName~<Ns.Class>.)&Category!=Slow)\|Category=Invariant`, the form the node wrote before #2288, is read as the node's own, and a class of it that is gone is left out without a line in the report. Failed on a flight already Held on its connected `--package` follow-up holds the leg itself and rings nobody (PIL401, see `hold-for-follow-up`). |
| `go-around flight/<code>/<leg> <why…>` | A fresh worker for a flying or failed leg. |
| `hold-for-follow-up flight/<code>/<leg>` | (PIL1552) The **Hold for <repo>#<n>** choice of a failed leg's leg-failed card, offered first (before **Start a fresh worker**) when the flight has a `--package` follow-up whose flight has not landed, and added to an open card when such a follow-up is recorded later. It makes the flight of each such follow-up that has none (with the lock let go), connects the failed flight to it as its consumer (the record-time path, so the land, `PackageWait` and pin path holds the flight and bumps its pin), puts the leg back to planned with its worker cleared and its report kept under a first line naming what it waits for, closes the leg-failed card and raises a Handled `leg-holding` card. The leg then starts again with a fresh worker once the follow-up has landed and its package is on nuget.org, its start brief carrying the packages to take. A follow-up whose flight is on a peer is waited for through a `PeerConnection`, which sets no package wait or pin, so the leg's report line and the card say whose release the next worker takes. A flight that is already Held on every `--package` follow-up not yet landed, each with a flight it is connected to (here or on a peer), needs no press (PIL401): `finish-leg failed` puts the leg back the same way itself and raises only the Handled card, no leg-failed card. Refused when the leg has not failed, the flight has landed, or no `--package` follow-up is left that has not landed or whose flight cannot be made. |
| `merge flight/<code> <head> [squash\|rebase\|merge]` | With every leg done: `gh pr merge --match-head-commit`, by the node's `merge-method` (rebase unless set otherwise) when none is named; refused when the PR moved past the head you reviewed, or the plane holds commits past it; then the flight lands. The PR is the one the flight opened: a fork's PR whose branch has the same name is never taken for it, nor another PR of the branch. The node and every session merge at the head the review read and no other, whatever head a card shows or they name; the person may name one they looked at. A head pushed since, from outside the plane too, is taken into the plane and read first, a merge commit as any other; a PR pointed at another base than its review read it against is not merged on that review. |

**A planned leg can be taken out** (`remove-leg`, `pilot leg remove <code> <leg> [why]`, **Remove** on the Flights page
for the next planned leg, which asks its why in a one-line field under its button): a leg planned by mistake, or made redundant by
an earlier one, no longer waits in the order for the node to fly it. Only a planned leg goes; a flying, done or failed
one is refused, naming its state. The legs after it close up the order (so their numbering and the next `plan-leg`
stay contiguous; to correct a planned leg use `plan-leg … replaces=<old>` instead, which leaves the flight no moment without a leg, #1839), a Handled card says the leg went, who took it out and why, and any card offering its start closes.
The flight then goes on past it as it does after a leg is done: its next planned leg starts, or, with every leg done,
its PR opens. The removal is journaled as a `legRemoved` event (the renumbered legs as `legChanged` ones), so a
restarted node and a client resuming the stream both replay it.

### Reviews

A flight's push never drops commits. Before it, the node fetches the branch: what the remote holds that the plane lacks is
merged in (a fast-forward when it can be), and when that merge conflicts it is undone, a Ring `push-diverged` card names the
remote head and the plane's head and says to merge by hand, and nothing is pushed. The push itself is plain (`git push -u origin <branch>`) and fast-forward only: **the node never rebases a pushed
branch and never pushes with `--force` or `--force-with-lease`.** A branch someone else has pushed is only ever added to. SE1's
PIL294 work was lost to a force push on 2026-10-27, and a lease only compares with a ref a fetch has refreshed.

`flight pr` pushes the plane (every time, so a go-around's commits reach the PR) and starts a fresh reviewer,
`<machine>-<flight>-review`, in the plane: briefed with every leg's goal and Done-when, the commits and the files, told
to read the diff and rerun what proves each Done-when, and to change nothing.

The node picks the review's **depth** when it starts it (`ReviewPlan.Choose`), from the usage figures (fresh ones only,
under 30 minutes old, of a window that has not reset), whether the repo is in `priority-repos`, and the diff's size
(`git diff --numstat` against the base: lines changed and files touched). The thresholds are named constants, not settings.

- **light**: the 5-hour share is at 80% or more, or the 7-day at 90% or more. One pass, no subagents, an effort one
  step below the reviewer's (low when none is set).
- **deep**: both windows below 50% and 70%, and a large diff (400 lines or 15 files; 200 or 8 for a priority repo).
  The reviewer range's max (opus at high built in) rather than its default, and up to three focused subagents, each
  checking one claim against the tree.
- **standard**: anything else, and any case where no fresh figures or no diff measure say otherwise: the reviewer's own
  model and effort, on its own, with no subagents or one at most.
- A **priority repo is never lighter than standard**, however high the usage; its deep threshold is halved.

The brief says the depth and why (`Depth: light (usage at 88%).`), the review row keeps both, and the PR-ready card
carries them (`Reviewed lightly, usage at 88%: <the reviewer's words>`).

- `pilot review pass <report>` from the plane offers the merge: the PR-ready card, with the review's words.
- **More work takes the merge back (#342).** `plan-leg`, `start-leg` and `go-around` on a flight whose merge is armed (the
  node's `MergeWhenGreen`, or GitHub's auto-merge) or queued in GitHub's merge queue take it back first: the node's arm is
  cleared, auto-merge disarmed, the PR dequeued (GraphQL `dequeuePullRequest`), the passed review turned back to Changes
  (the PR to draft), the PR-ready card's Merge closed, and a Handled `merge-taken-back` card says so and why. The merge is
  offered again only once the new leg is done and a fresh review passes. A disarm or dequeue GitHub refuses refuses the
  verb with that said, so a PR is never left armed under a new leg. The queue watcher skips a flight with a leg not done,
  so the node's own dequeue is not rung as a dropped merge.
- **Too late: the PR merged under the new leg (#342).** When GitHub shows the PR MERGED as a leg is planned, started or
  flying (the take-back, or PrChecks seeing the merge), a Ring `merged-under-leg` card says the merge went without the
  leg and its work goes to a new PR. The flight stays flying and is not landed: its PR and review are let go, its merge
  cards close, and the merged head is kept (`MergedHead`). When its legs are done, `open-pr` (the node's next step)
  merges the base as it now stands into the plane (`git merge --no-edit`, so the new PR holds only the plane's work past it, squashed or not), pushes plain, opens the new
  PR (`PullRequest` replaced) and reviews it as any PR. Landing after a merge refuses, with a ring, while a leg is not
  done, the plane has changes not committed, or it holds commits past the merged head; the plane is never removed then.
- `pilot review changes <changes>` rings with **Fix the review's findings** (a go-around of the last leg on its work as it stands, told the
  changes, nothing thrown away; a done leg may go around for a review; from the second round the button names the round and the model) and **Ready anyway**. The go-around's finish pushes and starts a fresh review by itself.
- GitHub is told the verdict (`gh pr ready`) before the node keeps it: **changes** mark the PR a draft (`--undo`), so it
  cannot be merged on GitHub with the fixes pending, and a pass (the reviewer's, or "ready anyway") marks it ready
  before the merge card is raised. A gh that fails refuses the verdict, which the reviewer says again. A PR opened for
  a review round starts ready, as the review runs on it; the merge card's merge still refuses a moved head.
- A flight whose legs are all done and whose PR's checks fail on its head goes around by itself, once a head, whatever its review state (none yet,
  changes or passed; not while a review still reads that head, #1351): the node sends the last leg round with the failing lines (the failing tests and the
  compiler errors of the failed run's log) and says so in a Handled line, after the rerun-first and investigation rules. The PR goes back to draft and the merge card
  closes. Only the leg's review go-around cap or a refused round rings ("fails its checks", **Fix the failing checks**); a flight on hold is left alone.
  The node's own `pilot/review` status is not CI (#1897): a head whose only failed check is that status (left by a changes review answered
  without a commit) is not sent round, investigated, rerun or refused a pass, and an armed merge stays armed beside it; the merge itself, the
  PR page and the cards still count it. A CI check that fails beside it acts as before and is the one named, whichever is listed first.
  A head whose CI failed only in a setup step (checkout, setup-*, cache) on a network error is run again once (`gh run rerun --failed`) with a Handled
  line, and nothing is sent round, investigated or refused a pass, an armed merge staying armed; a second failure at that head goes round as usual (#1992).
  When CI fails for real while a round or a review of the flight is being started (or a leg is no longer done), nothing is sent beside it:
  no second changes review, no ring, and the head is not kept as tried, so the next look asks again. A findings round waiting for admission
  is not a start; the failing lines go into its brief. Findings a leg finished after the verdict already answered are not put in the brief as not yet fixed.
  A head the branch has moved past (origin's head for the branch is another, as when a fix round's finish pushed while the look read the old one) is not
  sent round either: nothing is recorded and the next look judges the new head (#2155). A head someone else pushed is origin's head and is sent round, and
  so is any head when origin cannot be asked. A round already queued for a failed head is dropped once a newer head is green: with every leg done, the PR
  open on a head whose CI passes, the node closes the failed-checks cards, says so in a Handled line and reviews that head instead (after a restart too).
  The round stays while the new head's checks are red, running or unread, when the review's findings are not yet fixed, when another go-around waits (a person's, or an
  answered design question's), on a held flight and on a held review loop. A flight with a call out, a stuck one too, is left to the next sweep.
- A step latched for a real refusal (`LegCommander._rung`, keyed by verb and target) **ends the flight's admission wait** (`Latch`: `StampAdmitted`,
  then Queued and QueuedAt cleared on its legs and the flight), so the flight is no longer ranked first for its repo and the next flight starts at
  the following sweep. The start gate's hold writes no wait back for a latched flight. A start-leg, start-review or open-pr that goes through, by
  whoever asked and also when it only came to wait for admission, lifts the latch and the noted miss. A leg start that admission would make wait
  asks admission first (`AdmissionGate.Look`, no claim, lease or card) and so reads no GitHub; the merge is taken back first, as before, when the
  node knows it stands (`MergeWhenGreen`, a merge row, or an armed or queued PR row).
- A PR that conflicts with its base is the **node's own work, said to no one**: no card of any kind, no ring, no summary line. The node's
  update is `git fetch` + `git merge --no-edit` of the commit that GitHub says the base is at (`BaseTip`; of `origin/<base>` as it was fetched where GitHub does not say, and then no pass goes along)
  in the plane, aborted with `git merge --abort` when it conflicts, and then
  `LegCommander.ResolveConflictAsync` (one entry point for the PR sweep, a queue drop, the merge card, a PR recheck, the merge command and a
  PR open) puts it to a worker, once for each head of the base. A leg flying on the plane with a live worker is **told** to merge the base in
  and nothing else starts; with none flying, the last leg is **sent round** by the node. Either way the worker gets the conflict brief
  (`LegCommander.ConflictBrief`): the conflicting files (a test merge, `git merge-tree`), the merge base, what each side added in each file, the
  base's commits that touch it (`git log --oneline <merge-base>..<base> -- <file>`), and the rule: `git merge --no-edit origin/<base>`, keep both
  sides' work, on a version pin take the higher, rerun the check, push plain, never `--force`. A conflict round is not counted against the
  review go-around cap and is not held by the review loop, for a flight with a PR or without, but it does count toward the overall
  `max-go-arounds` cap (5 by default), so a base that keeps moving ends at the go-around-cap card; a passed review is turned to changes as for any
  done leg sent round. A worker that fails is followed at once by the next rung of the escalation, and only the last rung's failure reaches the person
  (one decision card); a worker that stops otherwise is the leg-failed card's to say. When no worker could be put on the conflict at all, a sweep
  writes why on the node's log and rings no one.
- **How a flight's branch is brought up to date** (`BringUpToDateAsync`, before every push and before the merge queue) is always a merge,
  in every repo, whatever its merge queue or the node's merge method: `git fetch`, a merge of the base (`BaseTip.MergeAsync`, titled as git titles `git merge origin/<base>`), a plain push. There is
  no rebase way and no `UpdateWay`; a repaired base (a base that is no branch on the remote) is the remote's default merged in, not rebased onto.
  GitHub rebase-merging a PR that holds a merge commit is its own business, and the merge queue's method decides only how the PR lands.
- **Every push of a flight's branch goes through `PushAsync`**, which calls `FetchAndMergeBaseAsync` first (it fetches and takes in
  what the remote holds that the plane lacks, `TakeRemoteAsync`, then merges the base in, the commit GitHub says it is at, a conflict aborted and refused saying how to resolve it), then refuses a head whose base is not an ancestor, or whose pushed history (`origin/<branch>`) is not an ancestor, then
  pushes plain. So PR open, a go-around's finish and the node's own update never push a
  branch behind its base. A go-around's last leg is brought up to date before its check runs: a conflict leaves the leg flying for its
  worker, whose brief says to merge the base in, rerun the check and push plain before it says done.
- **A merge never goes to the queue behind its base, unless GitHub's merge queue builds it on the latest base itself.** On a base with a
  GitHub merge queue the update is skipped on purpose, and the queue builds the PR on the latest base. `MergeableAsync` (the Merge verb, the node's merge, arming and re-running
  checks) fetches and tests `git merge-base --is-ancestor <base> <PR head>` itself, not only GitHub's BEHIND (which needs a "require up
  to date" rule), and GitHub's Behind state is refused the same way. A PR behind is brought up to date by `BringUpToDateAsync` (pushed,
  reviewed afresh), `MergeAsync` is never called, and the command says it is *behind its base* and the merge is offered again once the
  review passes; a conflict goes to the watchtower as in the update above. The checks guards (pending arms, failing refuses) then apply to the new head.
  The node's own merge (the merge armed at green, a recheck) is not refused for it: `RunAsync` answers Ok with way `updated`
  (`MergeWays.Updated`), the update closed the old head's cards, and the callers leave no Ring `NodeMergeRefused`, no `MergeDropped`
  and no failed recheck: a Handled line at most. Only a person's Merge gets the *behind its base* error.
  A repeat of a merge while the flight's first one is still running answers Ok with way `in-progress` (`MergeWays.InProgress`):
  nothing is merged yet, so its card stays open, the node and the armed-at-green merge neither report "merged" nor ring, and a
  recheck ends with the label off and a Handled line saying a merge is already running. The first merge's own result updates the card.
- **The node's merge queue (#395).** The node owns a queue per repo, as first-class rows like jobs (`MergeRow` in `Pilot.Contracts`,
  kept in `NodeState`, journaled as `mergeAdded`/`mergeChanged`/`mergeRemoved` and carried in `NodeMirror.Merges`; `pilot merges` prints
  a row per entry: flight, PR, repo, place, head, state, why). A Merge (by hand, armed at green, or by the node) adds one entry per
  flight, or gives the one it has the new head and keeps its place; it is no merge on the spot. The node takes a repo's entries in
  order (`MergeAsync`, `WaitTurnAsync`), one at a time per repo (another repo's queue is its own): `waiting` behind others,
  `updating` (shown as *taken*: the entry has its turn and the PR is looked at; the base is merged in and pushed, never a rebase, never a force
  push, only where the base has no merge queue or GitHub reports a conflict or Behind, and the entry says so then), `checks` (waiting for green checks, or for a
  passed review at its head: `AwaitsReview`, which `LookAtMergesAsync` takes at each look), `merging` (`gh pr merge`, or joining
  GitHub's own queue where the base has one), `merged` (the flight lands) or `dropped` with its why. **A merge needs a passed review at its
  head and green checks.** A head moved by a clean base merge alone, with the plane at the head the review read and nothing taken from the
  remote, keeps its passed review (`BringUpToDateKeepingAsync`: the review's `ReviewedHead` and its status go to the new head, and the PR-ready card
  is raised for it); any other change is reviewed afresh. A conflict or a failed check takes the entry out with its why and sends it on as
  before (the watchtower for a conflict); taking a merge back (#342) removes the entry. Only a flight with a merge command under way holds a repo's turn (`updating`, `merging`, `batched`: a batch holds it while its CI runs), so an
  entry left by a node that went away holds nothing. An entry armed in `checks` (its command ended) leaves the turn on purpose: the next
  entry is updated and merged, and the armed one is taken from the queue again when its checks go green: it is brought up to date by the same plain merge only where it is behind and the base has no GitHub merge queue (a base with one builds the PR on the latest base itself, and the entry says so, never "brought up to date").
  **No entry stands open with nothing driving it.** A merge command that ends in an exception (given up, the node stopping) drops its
  entry with why on its way out (`EndUnfinished`), and a batch that ends that way puts its members back to waiting first. At node start
  and at each look `EndLeftMerges` drops every `waiting`, `updating` or `batched` entry whose flight has no merge command under way, and
  every `checks` entry not waiting for a review whose merge is no longer armed (an arm cleared for a conflict or a stale base drops its
  entry too); `merging` rows are left to the landing, as GitHub's own queue may hold them, and end with their why when GitHub lets
  the PR go unmerged: `PrChecks` sees it taken out of the queue (a failed check, a conflict) or the PR closed, and `EndLeftQueue`
  drops the entry, so the repo's later entries move up. So `pilot merges` lists nothing in flight
  that nobody works on, and no place is counted for it. **The node's look never waits for a repo's turn:** the armed merge at green
  (`MergeWhenGreenAsync`), the node's merge and `LookAtMergesAsync` skip a flight whose repo has a merge command under way
  (`TurnHeld`) and ask at a later look, so a batch holding the turn through its CI stalls no other PR's look.
- **Merge batches (`merge-batch`, off by default).** With `pilot settings set merge-batch on` (in force at once), the entry that
  takes its repo's turn looks for fellows (`BatchAsync`): the repo's other waiting entries into the same base branch with a passed
  review at their head and every gate a single merge applies (`ReadyForBatchAsync`: the PR open at the entry's head with nothing in
  the plane past it, not conflicting or behind, checks green, and GitHub not saying changes requested, blocked or queued).
  **A batch lands by the node's own push of the base, so it forms only where the repo would take that** (#395): every entry merges
  by `merge`, the base has no merge queue (`MergeQueueAsync` is null) and no branch protection or ruleset rule
  (`BranchUnprotectedAsync`: `branches/<base>`'s `protected` false and `rules/branches/<base>` empty; an unreadable answer counts as
  protected). A plain-git push to a protected base is never attempted, and on a queue repo (tianwen, pilot) batching is GitHub's own,
  the ruleset's group size: the setting forms no batch there and each entry goes to the queue as with it off.
  **A batch forms only from merge commands that overlap:** one holds the repo's turn while at least two more wait behind it,
  as Merges pressed while another merge of the repo is under way do. The node's own asks (armed at green, by the node) come one at a
  time and are skipped while the turn is held, so they never batch. With two or more ready, `MergeBatcher` builds
  `pilot/batch/<repo>-<machine>-<start>-<n>` from the commit that GitHub says the base is at (`BaseTip`; the flight's `Base` is `origin/main`, the batcher is given the
  branch, `main`, as a PR is, and a batch whose base GitHub does not say is red) in a throwaway worktree; the machine code and a part random to the node's start keep two nodes of a
  fleet, and one node across a restart, off each other's batch branch, and a batch deletes only the branch it made. It merges
  each PR head in with `git merge --no-edit` and pushes the branch plainly. A pushed branch starts no CI in these repos (`dotnet.yml`
  runs on a push to `main`, a `pull_request` to `main` and a merge group), so the batcher opens a **draft PR** from the batch branch
  to the base (`OpenDraftAsync`, titled `pilot merge batch: #a, #b`) and waits once for its CI: green is that PR's checks passed and
  every run of the batch head completed; a failed check or run is red. No check and no run within `StartBudget` (5 min) is a batch
  whose CI never started: it falls back at once instead of holding the repo's turn for the whole `CiBudget` (45 min), and the repo
  is not batched again for an hour. The entries show state `batched`, the why naming the batch. On green the base is
  pushed to the batch head (a plain push, only ever to a full commit id read back from the batch: a failed or short `rev-parse` is a
  red batch, never a refspec that would delete the base), GitHub shows each PR merged by the batch's merge commits, which is the
  entries' own method, and each entry's command takes it as its merge. A push refused all the same (the base moved while the CI ran,
  so it is no fast-forward) lands nothing, and each PR is merged as a single entry. A PR that conflicts in the batch is aborted and left out (merged
  on its own); a red batch, or one with fewer than two clean entries, is dropped. In every case the draft PR is closed and the batch
  branch deleted again (worktree, local, remote), and the entries go on one at a time, none lost (`MergeBatchTests`; a flight a
  batch was tried for is never batched twice).
- `PushAsync`'s "base is not an ancestor" guard is tested with a `post-merge` hook in the test repo that resets the merge away
  (`APushStillBehindItsBaseAfterTheUpdateIsRefused`): the update claims success, the push is still refused.
- **The remote's commits are taken in, never refused or dropped.** `TakeRemoteAsync` merges what `origin/<branch>` holds that the
  plane lacks (a commit pushed from elsewhere, or history a worker rewrote) before the update, so a plain push is a fast-forward after a
  merge. After every move of a plane's HEAD the node makes (the worktree add, the fast-forward, each merge, rebase and reset), a plane whose repo has a `.gitmodules` has its submodules brought to the recorded pins (`PlaneSubmodules.SyncAsync`): an uninitialized one gets `git submodule update --init --recursive -- <path>` and a stale one is healed as below, while a checkout ahead of or diverged from its pin, or dirty inside, is left as it is, since it may be a worker's uncommitted bump (#1837). A plane whose only dirt is a stale submodule checkout (a clean submodule at an ancestor of its recorded pin) is healed the same way before the lay, the base merge and the shape step (`PlaneSubmodules.HealStaleAsync`); a checkout ahead of its pin, diverged from it or dirty inside still refuses (#1837). A merge that conflicts is aborted and a `push-diverged` card names both heads. A
  go-around's finish brings the branch up to date before its check, and the push after `Done` reuses that result instead of updating again.
- A PR GitHub has queued is never updated by a Merge (a push would drop it from the queue).
- A flight whose legs are all done and whose PR merged on GitHub lands on the next look even with no merge card open
  (dismissed after a rebase by hand moved its head), as one merged through its card does.
- Only the reviewer gives the verdict; the controller may pass one that asked for changes ("ready anyway"); the
  watchtower and the flight's other sessions may do neither. A merge needs a passed review. A reviewer that stops without its verdict, or never shows
  up, rings with **Review again** (`pilot flight review <code>`). No leg may be named `review`.

### Any PR's review

A PR pilot did not make, in a repo it may not fly, is reviewed from its link (#113):
`pilot review pr <owner>/<repo>#<n>` or `pilot review pr <its URL>` (the node's `review-pr pr/<owner>/<repo>#<n>`).

- **The clone.** The node reads the PR through gh (`gh pr view <n> -R <owner>/<repo>`: its head, base, title and author;
  one that is not open, that comes from a fork, or in a repo that the person may not push to is refused) and uses the repo's clone under its repo roots, found by its origin, as the new-flight wizard
  lists them. With none there it clones the repo once into its clone cache, `<data>/clones/<owner>/<repo>` (`gh repo
  clone`, so a private repo clones under gh's sign-in, and later fetches there ask gh for credentials and nothing else),
  and fetches into it after.
- **The worktree.** `git fetch origin pull/<n>/head`, then a worktree of the node's own,
  `<clone>/.claude/worktrees/review-<repo>-<n>`, detached at the head gh named: pinned, so a push after it does not
  move what is reviewed. A head that did not come with the fetch (it moved meanwhile) is refused, to be asked again.
- **The reviewer.** `<machine>-review-<repo>-<n>`, a fresh background session started as a flight's reviewer is (from
  the clone, `-w` into the worktree, on the reviewer's model), a job of the node: the leg watch rings when it stalls or
  never shows up, with **Review again**, and a session idle on a job of its own is compacted (see Compaction). Its
  brief is the flight reviewer's with no Done-when: read the PR's description and discussion and the whole diff against
  the base's commit (`BaseTip`), check each claim against the tree rather than the diff, never assert a defect it cannot prove (a
  doubt is a finding that starts `question:`; it goes to the author in its thread and starts no fixer on a passing
  review, pilot #1971; a `design:` finding is the controller's), name each finding's file and line, change and post nothing, and keep to one session.
  Claude Code starts no background session in a folder never trusted, so the clone cache needs `claude` run in
  `<data>/clones` once (which covers every clone made there); a start refused for it says so, and leaves no worktree.
- **The verdict.** From its worktree the reviewer says `pilot review approve|changes|comment "<summary>" --finding
  "<path:line> <what is wrong>" …` (the node's `pr-verdict`), once, with a `--finding` for each finding on a line of the
  head (its path from the repo's root): only it may, and on the gh login's own PR only `comment`, as GitHub takes
  nothing else there (its brief says so too). The node diffs the worktree against `origin/<base>` (three dots, as
  GitHub does) and marks each finding whose line is in a hunk's new side inline; GitHub refuses a whole review over
  one comment outside the diff, so the others go in the review's body under *On lines outside the diff*. It writes
  the review as GitHub takes it to `<data>/reviews/<owner>/<repo>-<n>.json` (the draft: `commit_id` the pinned head,
  `event`, `body` the summary and those findings, `comments` one per inline finding on its `RIGHT` side), and rings:
  a `pr-review-ready` card, *<repo>#<n>: review ready, <verdict>*, with the author, the head it read, the event it
  posts as and under whom, how many comments go inline, the draft's path and the findings, linked to the PR, and one
  choice, **Post**. The reviewer is stopped 90 s later.
- **Post.** The card's **Post** (`post-review pr/<owner>/<repo>#<n>`) puts the review on the PR as one review, under
  gh's login: the draft is written again with the event that login takes (`APPROVE` for approve, `REQUEST_CHANGES` for
  changes, `COMMENT` for comment, and `COMMENT` whatever the verdict on the login's own PR, as GitHub refuses the others
  there), then posted in exactly one call: `gh api -X POST
  repos/<owner>/<repo>/pulls/<n>/reviews --input <the draft's full path> -q '.id, .state, .html_url'`, run by the node
  with no shell. Never twice: the post is marked on the review before the call, the review GitHub made (its id, state
  and page) is kept on it and the card's outcome says it (*Post: review <id>, <state>, under <login>*, the card then
  linking to the review), and a second post is refused, as is one after a call that went and never said back (it may
  be on the PR; look there). Only a post GitHub refused outright may go again. Posting is a write to GitHub in the
  controller's name, a gate like a merge: refused from the watchtower, and from the reviewer.
- **Queued when green.** A review whose verdict is approve or comment puts its PR in the base's merge queue by itself,
  at the reviewed head (`IGitHub.MergeAsync`, `expectedHeadOid`), once the PR is open and not a draft, its head is
  still the reviewed head and its checks pass; the sweep polls, also after the card closed, and a Handled
  `pr-review-queued` card says it (*reviewed <verdict>, checks green*). Pending checks wait; failed checks, a closed PR or a changes verdict queue nothing (a new head is below), and the review is decided once (`QueuedAt` or `QueueNote` on
  it, so a restart does not redo it). A base with no merge queue raises a For-you `pr-review-merge` card with a
  **Merge** choice (`merge pr/<owner>/<repo>#<n> <head>`); GitHub refusing to queue is a `pr-review-queue-refused`
  card with the same choice. A repo in `no-auto-merge-repos` is never queued by the node by itself: its green review
  raises the same `pr-review-merge` card instead. A hand PR's merge or read that waits for GitHub's rate limit (REST out too) is said with its reset on the review's
  note and in one Handled line (*merges after the reset at HH:MMZ*), not as a refusal; the first sweep after the reset asks again.
  **Waits (#1776).** A passed hand PR that GitHub reads CONFLICTING (checked before its checks, since GitHub often runs no CI on one), or whose enqueue or
  merge GitHub refuses as conflicts, behind, head moved or a required check still expected (sorted by `MergeAnswerKind`, never by text), is not
  a refusal: the review keeps a note (*it conflicts with main: waits for a push that takes main in*) and `WaitingFor`/`WaitingSince`, no
  card is raised, and it stays in the sweep. The first look after a wait begins is the next sweep, then at most one per `QueueLookEvery`
  (in memory; after a restart it looks at once). A PR read MERGEABLE again drops a conflict wait; queueing, a replaced note or a fresh review ends any wait.
  A wait `WaitEscalateAfter` (6 h) old at the same head raises one For-you `pr-review-wait` card (through `RaiseOnce`, so a dismissal sticks) naming the PR,
  what it waits for, since when, GitHub's words and what to do; it closes on a moved head, a fresh review, queueing or a merged or closed PR, and while
  it is the PR's only card GitHub is read at `MergeReadEvery`. Every other refusal keeps its `pr-review-queue-refused` card.
  **A moved head (#1776).** A passed hand PR whose head is not the reviewed one never waits on a note alone. A move by its base only (GitHub's update
  branch, a merge of the base, documentation: `HeadWords` Repinnable and not Unknown, as a flight's re-pin) carries a pass with no points left for a
  fixer to make; one that still has such points is not carried, and the new head is reviewed (pilot #2022). A carried pass: the row's head moves,
  its note and wait clear, the `pr-review-wait` kind leaves `Raised` so it may ring for the new head, the `pilot/review` status is set on the new head saying
  it was carried and from which commit, the old head's Merge, queue-refused and wait cards close, one Handled `pr-review-head-carried` line is left, and the
  same sweep goes on to the checks and the queue. Any other move starts the review of the new head through `StartAsync` (a slot wait is the `_queued` path, so
  nothing asks twice); a start that throws becomes the wait *the review of its new head* with the reason, tried again and told once after 6 h. In a repo
  the node does not track the note stays and nothing starts. A PR from a fork is the person's to read and merge: no session of the node's
  works on one (`review-pr` and Fix it say so), it keeps the note when its head moves, and one that passed before gets the For-you `pr-review-merge` card, never a merge by the node.
  Nor does a session work on a PR in a repo that the person may not push to (`IGitHub.MayPushAsync`), whoever's clone lies here. A pass goes with a head only where its files are the very ones
  git itself makes of the read head and the base in it (`git merge-tree`, compared by the objects in the two trees: `TreeDiff.PastTheBaseAsync`), so no file name, attribute, mode, link,
  submodule or blank reads as no change, and what a merge commit adds by hand is seen. A file of the branch's own that the base changed too is read again as well, though git merges the two by
  itself (`HeadWords`), on a hand PR and on a flight's head that a worker merged the base into or that was pushed from outside its plane. Only where the node itself merges the base into the
  very head that was read, or lays that on it, does the pass go along with git's own work. The base is the commit that GitHub says its branch is at (`BaseTip`), whatever a clone has under that name;
  where GitHub does not say, no pass goes along. The node's git reads `origin/<branch>` as `refs/remotes/origin/<branch>` (`RemoteNames`), never as a tag or a local branch. It reads every object as it is
  (`GIT_NO_REPLACE_OBJECTS`), and so does the git of the sessions that the node starts. Markdown a session follows (`CLAUDE.md`, `AGENTS.md`, `PILOT.md`, skills,
  agents, commands, dot folders) is code, not documentation. A PR pointed at another base is reviewed again unless it brings the very same files there. A session merges a hand PR only at the
  head that a review passed; the person may go past what a review asked for. Never while a fixer is on the PR or waits for a slot (`TendFixerAsync` reviews its push), and
  a review with a `design:` finding is never carried. A review whose note is final at its head (checks fail, a refusal, the old *newer than the review*
  note) is looked at again when the PR watch lists the PR open at another head in a tracked repo; GitHub's own read must confirm the move, else the note
  stands, and each listed head is asked once. No GitHub call is made while nothing moved.
  **A head nobody read (pilot #2022).** A review that asks for changes, with no fixer on, due or waiting for a slot, is looked at the same way: once the
  watch lists another head and GitHub's own read confirms it, that head is reviewed, whoever pushed it (not for a fork, a flight's PR, an untracked repo
  or a PR labelled `pilot: skip-review`). One review of a PR runs at a time and the next sweep takes the newest head. A fixer session the node ended with
  its round that a message resumes is put back on the row by the next sweep (`fixerAdopted`), with no round or push counted; its push gets its review, and
  one that leaves nothing is ended quietly, with no nudge and no card.
  **A conflict is fixed, not waited on (#1776).** For the controller's own passed PR in a tracked repo (not a fork, no fixer on it or waiting for a slot, no unkept
  closed issue), a conflict ends the wait at once instead of after 6 h: `TakeBaseInAsync` (`PrReviews.Conflict.cs`) tries once per head (`ConflictTriedHead`,
  kept on the row, so a restart does not try again), from the queue's conflict, a refused enqueue, a queue drop for `MERGE_CONFLICT` (which clears `QueuedAt`
  and rings no card) and the recheck of an approve or comment review. A live session in the worktree that holds the branch is told once that the review
  passed and the base needs merging in, and nothing is pushed or started. Otherwise `MergeBaseIntoOwnBranchAsync` merges the base: pushed, the move by the base
  only carries the pass; a real conflict starts one conflict fixer through `StartFixerAsync` (`FixingConflict`). Any other failure goes in the note and the log,
  and the wait stands. Someone else's PR and a fork stay in the wait.
- **Whose words on GitHub count.** Anybody may comment on a public repo, so the node acts on, and hands to a session as words to follow, what somebody with a say in the
  repo wrote: its owner, a member of its org or a collaborator, as GitHub's `authorAssociation` has it (`RepoVoices`), or the login gh runs as. That holds for the comment
  that answers a design question (the PR's author's where they have a say), a reply on a finding's thread that a fixer is told of, and the hold comment that says who holds a
  flight and why. A planner and a reviewer read the issue and the PR's discussion themselves: their brief says whose words decide, and that anybody else's are a report to check.
  An issue counts by who opened it: one that somebody else did is a report and nothing more. It does not say that a failure is known, becomes no investigation, is no follow-up
  by its title alone, keeps no design, and a session's flight on it waits on the person's card (`assistant-ask`). A one-shot call that words or sorts issues runs nothing: it is
  given what it needs, and at most reads files (`OneShotCall`).
- **What a reviewer goes by.** The repo's rules are the base's (`CLAUDE.md`, `PILOT.md`): the branch's own changes to them, to a skill, an agent, a hook or a setting are part of what
  is judged. The sessions that judge a branch (a flight's reviewer, a PR's, a leg's validator) load the person's settings alone (`--setting-sources user`).
- **Searches (the owner's rule, 2026-12-30).** Every brief says the same, and so do the watchtower's rules (`Briefs.SearchRule`): no recursive search at a drive's root, in the
  home folder itself or in a OneDrive folder itself, but one in the closest subfolder with the file extensions named; in OneDrive a file that is online only is skipped, since
  reading any part of it downloads it. The **search guard** (below, with the merge guard) refuses such a search in every session.
- **While GitHub refuses GraphQL (#1464).** GraphQL and REST are separate buckets, and the node holds every gh call that spends GraphQL points
  once GitHub's limit (or the node's own hold, #1403) says "rate limit". The merge path's PR and checks reads (`PullRequestAsync`,
  `PullRequestOfAsync`, `ChecksSummaryAsync`, `FailedChecksAsync` and the two reads of a rerun or a failed run) then answer over REST
  (`LegTools.GhCliRest.cs`: the PR, its head's check runs and commit statuses, bucketed as `gh pr checks` does), so a red check reads as failing,
  never as unknown; a refusal of REST too fails the read as before, its reset the earlier of GraphQL's and core's. The merge state stays GraphQL only.
  **The merge itself** (`GhCli.MergeAsync`) goes over REST where the base has no merge queue: `PUT repos/{owner}/{repo}/pulls/<n>/merge` with
  `merge_method` and `sha` (the reviewed head), never `gh pr merge`, so a rate-limited GraphQL no longer holds a green PR. The queue decision
  is kept per repo and base: GraphQL's `isMergeQueueEnabled` while it answers, else the last answer, else the base's `merge_queue` rule read
  over REST (`rules/branches/<base>`). Joining a merge queue has no REST form and stays GraphQL, so a queue base still waits for the reset.
  REST's refusals sort through the same `MergeAnswers` table, and a rate limit is a `RateLimitedException` with its reset. The node reads the GraphQL budget and a refusal's reset from a GraphQL response's own X-RateLimit headers, the bucket GitHub enforces. `/rate_limit`'s graphql figure is another bucket that showed room while GraphQL refused (#1305: 1,056 used against 357 in the same minute on 2026-12-18), so only its core figure is read. A landed flight's
  issue is closed over REST (a comment, then `state=closed`) when `gh issue close` is rate limited. `FakeGitHub.RefuseGraphQl()` hands a test
  a real `GhCli` whose GraphQL answers the rate limit (`RestMergeTests`).
- **GitHub unreachable (#1934).** A gh or git failure that only means GitHub cannot be reached (`GitHubReach.IsUnreachable`: no such host,
  refused or reset connection, `gh timed out`, no HTTP status) is `RefusalWays.Unreachable`, not a refusal. A flight's next step (start-leg,
  open-pr, start-review) and the review start at an unread head wait: `FlightRow.GitHubAwaySince` is stamped once, no miss is counted, nothing
  latches and nothing rings, and every sweep asks again. `pilot status` says `waiting for GitHub to be reachable` with since when, for a holding
  flight too (not for a flying or in-review one); the words clear when the step answers anything else. A step that stays unreachable for
  `GitHubReach.LongOutage` (15 min) while GitHub answered other calls counts as a miss and rings at the second. When GitHub as a whole has been
  unreachable that long, one For-you `github-unreachable` card about the node says since when and how many flights wait; they go on by themselves,
  and the node closes the card once a call is answered after it (never just because a restarted node has seen no answer yet).
- **A flight moved under its step (#1982).** A command refused because the flight changed while its GitHub and git calls were out
  (`changed while GitHub and git were being asked`, a `FlightMovedException`) is `RefusalWays.Moved`. For the node's own next step (open-pr, and
  the review start at an unread head) it is a wait: no miss, no latch, no card, a miss already noted is left as it is, and the next sweep asks
  again and finds a PR its branch made meanwhile. It is bounded by `StuckAfter`: the same step refused so for longer than that after the first
  time counts as a miss again, so a writer that moves the flight on every sweep still rings at the second miss. `InvestigatorHold`
  and the CI wait (`CiWaitSince`, `CiWaitWhy`) are the node's own marks, so `Unmarked` drops them and writing them is no change.
  A finish-leg takes the leg-end mark that `Due` reads when it is asked, before the peer ask and the lock wait, so the sweep starts nothing of
  the flight meanwhile; the node's own `open-pr` re-checks the mark under the lock and is refused busy while it is held, before any git or
  GitHub call. The finish's own advance at its end still opens the PR, since the mark is cleared before it. A person's `open-pr` is unchanged.
- **The verdict in words, and one call per head (pilot #2072).** One function (`PrReviews.VerdictSaid`) words a review for the `pilot/review` status, the
  authoring session, its card and a recheck: `asks for changes at <head>`, or `approved` / `commented at <head>`, with `N not-blocking points to make` and their
  keys when any are left. A session that holds the branch of a passed PR with points is told each point, that nothing blocks, that no fixer started, and that
  the PR merges once the points are made and the new head reviewed. A review of a head an earlier round read is told the head has not moved: each point keeps its
  blocking or not-blocking call. A blocking finding on the path and line of a not-blocking point of that head is refused, naming the point (`must-block:` is the
  one way past), and such a point answered `not addressed` forces no changes: it stays a point to make. A second read of a design question keeps its own rules.
- **A start that waited, at a moved head (pilot #2298).** A fixer the node starts by itself (after the post, for the points of a pass, from the wait for a slot)
  whose review's head is no longer the PR's starts no card: the sweep starts the review of the new head instead, and tries again while it cannot. A fixer a
  person asks for is still refused. In the wait for a slot a review asked for takes a waiting fixer's place, and says so; a fixer never takes a waiting
  review's. A card about a start that waited names what waited, the fixer or the review.
- **Nothing left behind.** Once that card closes (dismissed, or answered), the reviewer is stopped if it still runs and
  the worktree is removed, whatever it holds (a build's output is nobody's work), at once and by a sweep every 30 s
  that a node restart cannot skip. One held open is said on a For-you `pr-review-left` card and tried again. A fresh
  `review pr` of the same PR ends the last review first. The clone, the cache's or the person's, stays, and so does
  the draft.

- **A pass that leaves points is not ready yet.** On a PR no flight owns whose review passed with points a fixer is going
  to make, the fixer starts as soon as the verdict is posted (also when the post went out after a rate limit), whatever the
  checks or the merge state say; its brief names a base the PR conflicts with and a check that has failed. Only the merge
  waits, until the fixer's push is reviewed and its checks are green. The node starts one such fixer per head: one that
  ends its turn without a push is resumed once, then ended with a `pr-fix-ended` card. The PR reads `pilot: fixing` only
  while a fixer is on it or is being started, and `pilot: points` while the points wait with none (a slot or a usage limit,
  a claimed head, a branch the authoring session holds, a start that failed, a fixer that ended), never `pilot: passed`
  (the `pilot/review` status keeps the verdict). Points that wait longer than one sweep raise a For-you `pr-points-waiting`
  card, once per head, naming what holds them, with **Fix it**; it closes when a fixer starts, the head moves or the PR
  closes. A claim, a stated end and an authoring session that holds the branch raise none, being said already. A PR whose
  every issue is closed gets no fixer until **Keep it open** is pressed on its `pr-closed-issue` card. A recheck starts no
  points fixer itself: it says on the PR what holds the points and what moves them on, and the sweep after it starts one that may.
  `mq.sh enqueue` of the merge-queue skill refuses a PR that reads `pilot: reviewing`, `pilot: changes`, `pilot: fixing`
  or `pilot: points`, or whose `pilot/review` is pending (`--as-is`, on the person's word, queues it all the same). The
  queue is read again once the fixer's worktree is made, so a PR queued meanwhile gets no fixer. tianwen#2788 read passed
  with a point left, was queued by hand as its fixer started, and merged without the fix.
- **`pilot prs` and the Pull requests page say what the label says** (#2021). The state and review words come from GitHub's
  merge state and pilot's mark on each row: the label this node wrote last for the PR's head (kept on the review row, so
  a row says it at once, before GitHub is read again), else the `pilot:` label GitHub gave with the row (a flight's PR, a PR
  another node reviews, or a push past the head the label was written for). GitHub's `pilot: passed` counts only where the
  head's own `pilot/review` status passed, since a label stays on when the head moves: a pushed head nobody has read has no
  review word and offers Review. A review's start writes `pilot: reviewing`, and one lost in a restart takes it off again. A PR GitHub calls ready that is marked
  reviewing, fixing, points, changes or addressed is not shown, counted, ranked or marked as needing you as Ready: it reads
  `Reviewing`, `Fixing`, `Points left`, `Changes requested` or `Awaiting review`, the review column says the mark, and the
  page offers no Merge for it. A passed one reads as before. A node that keeps no mark sends none, and its rows read as ever.
- **A fixer for a changes verdict** (#290). Once a changes verdict is posted on a PR no flight owns, in a repo the node
  tracks (a clone under the repo roots, never the clone cache): on the controller's own PR the node starts one fixer,
  `<machine>-fix-<repo>-<n>`, in a worktree `<clone>/.claude/worktrees/fix-<repo>-<n>` on the PR's own branch, told
  the report and every finding, the repo's CI build and test (`-c Release` for a SharpAstro repo), and to merge
  `origin/<base>` in rather than rebase, push without force, comment on the PR once with each finding and its fix, and
  end its turn. A fixer that ends its turn with the head unmoved is resumed once, then ended with a For-you `pr-fix-ended`
  card. When nothing should be pushed (the author is fixing it, the work is superseded, every point asks for no change)
  it says so first with `pilot review end-fix <pr> <reason> [--superseded] [--no-change-needed]` (pilot #2100), taken only from the PR's
  current fixer: the node ends it once its turn is over, raises no `pr-fix-ended` card, starts no fixer by itself at that
  head and leaves one Handled `pr-fix-ended-on-purpose` line with the reason. A person's own press still starts one and a
  new head is reviewed as usual; if the author pushes first it is ended without a head-moved card, and if the fixer itself
  pushes after saying so the statement is void (a branch reset backwards is someone else's move).
  The statement is about the head the PR has as it is said, so what the fixer pushed before it, in this session or before a reboot, does not
  void it: that pushed head is reviewed once the fixer is ended, and no fixer starts there by itself. `end-fix` is refused, to be run again,
  while GitHub does not answer or still shows the head from before the push. On a passed review
  the points it left keep holding the merge, unless the fixer says with `--no-change-needed` that they need no change.
  A person's press that is refused leaves the statement and a claim as they were. Commits it left stay in its worktree (`pilot review push-fix` pushes them).
  With `--superseded` nothing it made reaches the PR or a follow-up PR by any path of the node: its commits and files are
  saved as a patch under `fix-patches` (the Handled line names it, and no fixer is told to apply it) and the node's own
  fix worktree is removed (a borrowed folder is left in place and forgotten). When the patch cannot be saved or the folder
  not removed, the folder is kept and marked: the hold, the follow-up PR and `push-fix` push nothing from it, and the
  `pr-fixer-work-held` card says why and offers only **Keep as a patch**. The row remembers the statement past a person's
  press, a claim, a reboot and a new head, from the moment it is said, so a later fixer works detached at origin's branch (the clone's local branch, which may still hold
  those commits, is neither used nor changed) and its brief gives the reason, the patch and that neither is to be pushed
  or applied. After a plain end the next fixer's brief gives the reason.
  Something that stops a fixer (a failing
  build, a refused push) is a PR comment instead, so the person is asked.
  The session fixing a PR's findings itself can say so before any fixer is in its way: `pilot review claim <pr> [why]
  [--for <time>]` (pilot #2100). No fixer starts by itself at the head the review read until that head moves, the claim is
  given up (`pilot review unclaim <pr>`) or its time is past (2 hours by default, 12 at most). A reviewer the author told
  says the same with its verdict: `pilot review changes ... --author-fixing "<why>"`. The claim is stated, never worked
  out from worktrees, and holds fixers only: reviews, checks and the merge queue go on. It leaves one Handled
  `pr-fix-claimed` line naming who, why and until when, and `pilot status` shows it. A fixer already on at that head is
  ended, its work kept as a patch the next fixer is told of, and nothing is pushed; one that pushed already makes the
  claim refused, and its push is reviewed. When the claim ends with the head unchanged and the review asking for changes,
  the fixer starts as it would have. A person's **Fix it** goes through and ends the claim. The claim is refused for a
  flight's PR, a PR with no review here, a head the review did not read, the watchtower on its own and a flight's session.
  On anyone else's PR a For-you `pr-fix-offer` card has a **Fix it** choice (`fix-pr pr/<owner>/<repo>#<n>`)
  that starts the same fixer. A finding written `question:` is no point to make: the fixer's brief lists it apart, under "Questions the review asked
  (not points to make)", with its thread's replies and resolution, and it ends "not work" with the answer when the code or its thread answers it, else the PR
  comment says it is left for the author; no change is made on its words (pilot #1971). A re-review marks an earlier question point as a question and answers it
  `not work: a question`, never `addressed` because the code changed. A finding the reviewer starts with `design:` is a question for the author with its options
  listed, each saying what criterion it `misses:` (the PR's issue ACs, the PR description, the repo docs the PR touches).
  When exactly one option reaches the criteria the node decides it (a `DecisionByKinds.Node` decision, mirrored by
  `DesignDecisionMirror`, recorded and posted) and the fixer starts or the last leg goes round, as for an answered
  question. It rings a `pr-review-design` card, naming the criterion each option misses, only when no option reaches them,
  two reach them and differ in what the owner gets, or the question changes the criteria. An open card clears itself,
  closing with a Handled `DesignSettledKind` notice, when a later review settles the question, the head no longer asks it,
  or a fixer, the watchtower or the PR's conversation answers it. An untracked repo gets nothing. One fixer per PR, never a second, and the
  review ending takes neither the fixer nor its worktree (a fresh review of the PR carries them on).
  **Rounds.** Each sweep looks at a PR a fixer is on. A head past the reviewed one means it pushed: the fixer is stopped,
  its worktree removed (one held open is a card, tried again) and one fresh review starts at the new head, carrying
  `FixRound`. That review is queued by the same green-checks path as any approve or comment; a changes verdict starts
  the next fixer with the round plus one and the new findings, and, when the points stop converging (the one rule of #1371, as for a flight's review loop: a blocking settled point comes back, a blocking point is still open after two fix rounds (a hand PR's review asked for again with no fixer before it spends none, #2297), a fix round touched none of the files its findings name, or the 8-round guard), rings a `pr-fix-capped` card with the findings and a link instead of starting another; **Allow one more fix round** lets exactly one more fixer start. In a changes round a finding that starts `Not blocking:` is filed under Not blocking, not Blocking: it keeps its number and the next review answers it, and it holds no loop (#2112). A fixer whose
  session ended with the head unmoved (and not paused: while the account is on its usage limit, or when its last turn carries an API or usage-limit error, an ended or idle fixer is left alone and looked at again next sweep, and no review or fixer starts then, but waits with a Handled `pr-review-waiting` line naming the reset; a fixer the ledger records as crashed gets its one resume like a finished one, #1439) leaves a For-you `pr-fix-ended` card with **Fix it**, which resumes in the fixer's kept
  worktree when it holds work the PR lacks. When that work has commits and the PR is not from a fork, the card also offers
  **Push its commits** (`push-fix`): a plain fast-forward push of the worktree's HEAD to the PR's branch, then a review of the new
  head; it is refused when the PR's head moved (the work stays in the worktree). When git cannot read the kept worktree the card offers neither, only **Review the PR again**, since no fixer starts on a folder git cannot read. A held fix worktree git can read (`pr-fixer-work-held`) offers **Keep as a patch** (`keep-fix-patch`, `pilot review keep-patch <pr>`): everything the folder holds past the PR's head goes to `<data>/fix-patches/<owner>/<repo>-<n>-<base>-<stamp>.patch`, and the node's own fix worktree is removed (a borrowed folder is left in place and forgotten), so the PR is no longer held. The same patch is saved when a fixer is stopped because someone else moved the PR's head (`pr-fix-head-moved`), and is carried to the PR's next fixer, whose brief names it; the work-held card also offers **Hand to a new fixer** (`keep-fix-patch` with `fix`), which keeps the patch and starts that fixer on the new head. A fixer stopped this way gives its fix round back unless one of its own commits reached the new head, its own being its HEAD's first-parent line past the reviewed head, so a commit it merged in from someone else does not count (a round 1 on someone else's PR stays spent, since a round above 0 is how the node remembers that Fix it was chosen there); the card says which, and the count is made once the fixer is really ended. The conflict fixer (#1776, `FixingConflict`) is briefed that the review passed and the PR conflicts with its base: merge `origin/<base>`, keep what both sides do, build, test and push plainly; if the sides cannot both stay it pushes nothing and says so in the PR comment. It changes neither `FixRound` nor `FixPushes`, and the cap does not stop it. Its push gets the fresh review as any fixer's; one that ends without a push, after its one resume, raises the `pr-review-wait` card at once with **Fix it**, and no fixer starts by itself at that head again. `FixPushes` counts the rounds whose work reached the PR and only changes the cap card's words ("N of its M fix rounds pushed"); the cap itself counts fixers started, minus the ones given back. A sweep also repairs a row the old code capped this way (no `FixPushes`, a carried patch, a `pr-fix-head-moved` card after the last start): the round is given back and the patch's fixer starts. A patch not carried by a PR is removed by the next save once it is 30 days old (`FixPatchKeep`). The node presses Fix it, never the push (unbuilt
  work is the person's to push); a PR merged or closed
  ends the fixer and its worktree. A review started by hand keeps the round count rather than resetting it.
  The node presses no card that is the second occurrence of a fault (pilot #2100): a repeat task names it, or a card of the same kind
  on the same subject came at most 24 hours before it and counts as `RepeatDetector` counts one (not closed as superseded, or as
  still-running for a stray), task or no task yet. This holds for every card it presses (`pr-fix-ended`, `stray-process`,
  `pr-fix-pushed-unreviewed`). Such a card stays open for the person and the investigator, `node.log` says so once per card, and it
  goes to the ring judge as any card the node does not press.

`pilot status` lists the reviews not over, and under a review whose fixer is on, `fixing, <fixer>, round <n>`; such a
review stays listed after it closed.

**The two rounds of a design question (#1855).** A PR's review is evaluated in up to two rounds before it rings the person:

- **Round one runs alone.** Its fixable findings go to fix rounds as before (the fix rounds, held by the one rule of #1371 when they stop converging, #290).
  A finding that is a design question the criteria do not settle (no option misses none, or two do and differ) no longer
  rings at once: the review is marked `DesignReads` 1 and the sweep starts a second read once the first review has ended.
- **Round two is a second read.** A fresh reviewer is briefed with the open question, its options and what each misses, and
  told to settle it, never by inventing an option. One option that misses none is decided by the node as it decides one
  after a first review (recorded, posted on the PR, a fixer started); a question the criteria already answer is dropped and
  its verdict goes on as any other; only a question still open after the second read rings, as one `pr-review-design` card whose
  detail names both reviews and what each said the options miss.
- **What ends it early.** An answer given while the second read is due or running (`review fix` with words, or a comment by
  the PR's author or gh's login that the node reads) wins: the due read is dropped, a running reviewer is ended before the
  fixer starts, and no second read or ring follows. A comment made since the first review's post counts, also one made while
  the second read ran and read once more when its verdict comes. An answer the node refuses (a tag the review offers no option
  for, the watchtower's answer on another author's PR) leaves the read due or running and stores nothing. The pending status
  says the second read is due as soon as the question is held. A PR merged or closed meanwhile clears the read and rings nothing. A PR a
  flight took over meanwhile rings as a flight's PR does. A second read that cannot start rings the first
  review's question once, its detail saying the second read could not start and why; a wait that passes by itself (a usage limit,
  GitHub's rate limit, GitHub unreachable) is no failure: the read stays due and the next sweep asks again. A node restart takes up a due read
  from the stored row, and restarts a running one as a second read. A second reviewer that stops without a verdict
  rings through the review-stalled ladder, and its Review again stays a second read.
- **What it holds.** While a second read is due or running the PR is not queued or merged.
- **What it does not touch.** A second read is not a fix round: `FixRound` and `FixRoundsAllowed` stay as they are, and the
  cap is unchanged. A flight's own PR (the flight's review is its own) and a repo the node does not track have no second
  read and ring as before. With autopilot on, an investigator still takes the card after it rings.

`pilot status` says `a second read of its design question is due` for a closed review that waits for it, and
`the second read of its design question` for the one that runs.

### The org's `pilot-review` property: every open PR (#270)

A repo's own say in how much of its PRs the node reviews is the org's custom repository property `pilot-review`, read from
`repos/<owner>/<repo>/properties/values` (kept 10 minutes; a failed read counts as `flights` and is asked again after a minute).

- **Values.** `off`: the node reviews nothing in the repo. `flights` (the default, also for an unset property, any other word, a repo outside an
  org or a read that failed): only the PRs of the node's own flights, as before. `open-prs`: every open PR head too.
- **What `open-prs` does.** On each look of the PR watch (no GitHub call of its own for a PR it skips) the node starts a review of every open PR whose head
  has none, as `pilot review pr` starts it, by the node: a new PR, and a push to one already reviewed. The older head's review ends and its cards close as
  superseded by the push. Each start leaves a Handled card naming the PR, the head and why (a new PR, or a push after a review at the older head).
- **The skips**, in this order: a flight's PR (any node's: its row names a flight or its head branch is `flight/...`); a PR labelled `pilot: skip-review`
  (a person's label, which the `pilot:` label swap leaves); a fork; a draft, unless the node's own changes verdict made it one; a head with a
  `pilot/review` status; a head this node holds a review of or already tried (each head once: a refused start raises one card for it); a PR whose fixer is
  live (the fixer's push is reviewed by the fixer path). Only a PR left after these reads its repo's mode.
- **Which node acts.** The node that searched the repo itself (`PullRequestWatch.LookedHere`): a repo taken from a peer's read is that peer's, whoever that read says it is from. A granted peer that holds a flight on,
  or a review of, the PR keeps it (one that does not answer holds nothing).
- **The start gate.** The node's own start waits on the start gate's 5-hour limit as a leg's start does (one Handled card says so, once per window), and then on
  the Opus cap as any review. A review a person asks for keeps today's rule.
- **One-time setup (the controller's; org settings are not a plane's).** Define the property once, then set it per repo:

```bash
gh api -X PUT orgs/SharpAstro/properties/schema/pilot-review -f value_type=single_select -f 'allowed_values[]=off' -f 'allowed_values[]=flights' -f 'allowed_values[]=open-prs' -f default_value=flights -F required=false
gh api -X PATCH orgs/SharpAstro/properties/values -f 'repository_names[]=pilot' -f 'repository_names[]=tianwen' -f 'properties[][property_name]=pilot-review' -f 'properties[][value]=open-prs'
```

### The `pilot: recheck` label

The node sets one `pilot:` label on a PR to say where it stands (`reviewing`, `changes`, `fixing`, `addressed`, `passed`, `conflicts`, `queued`).
`pilot: recheck` runs the other way (#286): a person puts it on any open PR of a repo the node tracks to have pilot look
at it again, whoever worked on it. The node looks for the label in what its PR watch reads (`PrRecheck`, no GitHub call of its own for a PR without it)
and takes a labelled one when it is its own: it holds the flight on that PR, else its own review of it, else no peer node it holds a
grant for does (a peer that does not answer holds nothing). A PR a peer holds is left to that peer, label and all.

What the watch has may be another node's read, so a label there only says where to look. Before it does anything the node reads that one PR from
GitHub, its labels included, and where the label is not on it nothing is done and no card comes.

- One recheck of a PR runs at a time, keyed by repo and number, in memory. A label put back while one runs (seen gone,
  then seen again) runs it once more after it, never beside it; one seen again after the recheck consumed it runs it again.
- A PR pilot never touched starts a review as `pilot review pr` does, and its label becomes `pilot: reviewing`. One
  merged or closed meanwhile loses the label; one already in the merge queue is left with `pilot: queued`; each leaves a
  Handled line (*recheck of pilot#253: already queued*).
- A recheck that cannot run (gh cannot read the PR or the review cannot start) keeps the label and raises a For-you
  `pr-recheck-failed` card. It is not tried again until the label has been seen gone, so a PR that cannot be rechecked is
  not tried at every look: take it off and put it back to try again.
- A recheck reads the PR afresh from GitHub, does one thing, replaces `pilot: recheck` with the one `pilot:` label for where
  the PR then stands, and leaves a Handled line saying what it did. A PR already merged or closed, or in the merge queue,
  is handled the same for all three kinds below.
- **A flight's PR** (the node's own flight on it): a conflict or a PR behind its base has the base merged in as the queue-conflict path
  does, and its review restarts (a merge that conflicts goes to the watchtower); red checks on a passed
  review go back as changes (the node sends the last leg round itself, and the label reads `pilot: fixing` once the round's worker is up); a head the review never read is reviewed afresh; a passed, green, clean one goes to the merge
  queue by the usual merge rule. The explicit ask bypasses the once-a-head sets of the timed `PrChecks` look.
- **A PR pilot reviewed with `pilot review pr`** (no flight): a head that the last verdict did not read (a carried pass's head included), judged by the
  read the recheck makes itself, starts a fresh review (*head ab12cd34 was not the one reviewed (0f9e8d7c), review restarted*, label `pilot: reviewing`),
  unless a fixer is live on the PR, which it is then left to; a conflict or a PR
  behind its base on the controller's own branch (author is the gh login, branch in the base repo, not a fork, no fixer
  on it) gets its base merged in (`git merge --no-edit`) in a throwaway worktree of the clone pilot holds, is pushed plainly (a
  fast-forward of the head read: never a rebase, never a force push, as with a flight's branch), and reviewed afresh (*main merged
  in, review restarted*, label `pilot: reviewing`); anyone else's, or one whose base merge conflicts or cannot be pushed, raises a For-you `pr-recheck-conflicts` card saying why, and the label becomes
  `pilot: conflicts`; an approved or commented review at
  its head whose checks are green goes to the merge queue through the same rule as #279 (`QueueWhenGreenAsync`, which
  keeps a no-auto-merge repo and a base without a merge queue as a card for you), label `pilot: queued`; anything else
  says *nothing to do* and why (checks still running, review asks for changes, review still reading it), with the label
  for where the review stands (`passed`, `changes`, `reviewing`).
- **A recheck that does nothing** (a flight's PR or a hand one) also comments once on the PR: the head, the reason and what would move it on. The comment
  opens with `<!-- pilot:recheck -->`, so it is never read as the answer to a design question. A comment GitHub refuses is a For-you
  `pr-recheck-unsaid` card saying the same.
- **A PR pilot never touched** starts a review, as `pilot review pr` does (above).

### Cards that close by themselves (pilot #2220)

A card closes by itself once the node reads the fact that settles it, with nobody asking. `pilot ring` and `pilot flag` (and the MCP tools)
take `--settled-by`:

| Form | Holds when |
| --- | --- |
| `flight:<repo>#<n>` | A flight on issue `n` that has not landed, or was made after the card, on this node; a reachable peer's flight counts too. |
| `merged:<owner/repo>#<n>` | The PR merged. |
| `closed:<repo>#<n>` | The issue is closed. |
| `landed:<CODE>` | The flight landed (archived or not). A flight moved to another node or folded into another has not landed. |

`<repo>` is a tracked repo's folder name or `owner/name`. Another form, a repo the node does not track, a `handled` line or words for an existing
card (`card/<id>`) are refused, naming the forms. A fact that holds already raises no card, and the answer says which fact it is. Otherwise the
card's detail ends in one line saying what closes it.

`CardSettler` looks at the open cards when something changes, from what the node holds (flights, landings, review verdicts and the merge queue), and once a
minute, when GitHub and the peers are asked too: at most every 5 minutes for a card, and not while the GitHub budget or an outage holds. What cannot
be read (GitHub silent, rate limited, a peer that does not answer) is never a yes, and the card stays open. It runs the checks of `StaleCards` for a
flight's and a PR's cards too, not only after a summary (the person's decisions are never closed so), including a gone hand PR's lost, waiting and
queue-dropped cards. A `merge-failed` card whose checks pass is left to the merge look, which turns it back into the Merge offer. Each closed card leaves one Handled line naming the fact. A card held for an investigator is left alone, and its fact is checked
just before it would be shown.

#### A card held while the same thing is tried again

A card of the node's own about something that failed (a fixer, a review, a push, a merge queue, a refused script) is not shown while something
still tries it. It is raised held (`CardRow.Held.By` is `retry`): open in Handled, and no client counts, lists or notifies a held card, and the digest, the
summary and the watchtower do not say it as open. `CardRetries` answers from the node's rows what still tries, or nothing:

| Cards | Held while | Shown when |
| --- | --- | --- |
| `pr-fix-failed`, `pr-fix-ended`, `pr-fix-head-moved`, `pr-fix-pushed-unreviewed`, `pr-fixer-work-held` | A fixer of the PR works, is saved for a restart or waits for a slot; a review runs or waits for one; its commits are being pushed; or the node is about to press the card and has not looked at it. A `pr-fix-ended` or `pr-fixer-work-held` card that names commits not on origin also waits for the next minute sweep to read its fix worktree again. | Nothing of that is left. |
| `pr-review-lost`, `pr-review-waiting`, `review-stalled` (a hand PR's) | A review of the PR runs or waits for a slot, or a fixer works on it. The review a stall card is about does not hold it; a newer one does. | Nothing of that is left. |
| `stopped-unpushed`, `unpushed-head` | A minute sweep has not yet read git again after the raise; then a leg flies (its finish pushes), a push is under way, the node opens the PR, or it starts the review of the new head, which pushes. | A sweep found the commits still not on origin and nothing pushes them. `push-diverged` and `push-blocked` need a hand and are shown at once. |
| `queue-dropped`, `merge-dropped` | The PR is queued or armed again, a leg is sent round for it, or a review of a newer head runs. A shown card is held again when one of these starts. A removal whose failed checks are being run again raises no card until their result is in. | Nothing of that is left. A second drop is a card of its own. |
| `pr-review-queue-dropped`, `pr-review-queue-refused` | The PR is queued again, a fixer works, or a review runs or waits. A shown card is held again when one of these starts. | Nothing of that is left. A second drop is a card of its own. |
| `script-refused`, `script-unreviewed` of a job a session handed over | The session is live and at work. The card of a leg's check that could not be reviewed is not held. | The session stops, waits or ends with no script of that folder accepted since. |

The settler looks at a held card as at any other. A review verdict given since the card closes it with one Handled line (a `pr-fix-failed` or
`pr-fix-ended` card only on `approve` or `comment`, which pass the PR, as `changes` starts a fixer), as does its own fact, and so does a try
that went through (the commits pushed, the PR queued again, the script accepted). After 6 hours (`PrReviews.WaitEscalateAfter`) a held card
is shown with what it still waits for. A card bound for the ring then goes the way of any ring: the investigator holds it, else the ring judge is asked.
A held card survives a node restart and is judged again on the first look; one that waits for a read of git waits for the restarted node's sweep. A press
the node's rules turn down or that is refused ends that wait. `RepeatDetector` counts a held card by the bin it was raised for.

A fixer that is not needed (one works on the PR already, or the PR is merged or closed) is no failure: no card, one line in node.log.
A fixer that started lets a later failure of the same PR raise its card again.

### Liveness: no flight derails silently

The node watches every flying leg's worker (`LegWatch`, every 30 s) and never leaves a stalled one unnoticed:

| The worker | What the node does |
| --- | --- |
| stopped by the usage limit, with a reset time | A For-you card saying when it resumes; 2 min after the reset, says "carry on" to it (resumed as a real turn) and closes the card. Stopped again on the same reset, it rings. |
| stopped by the API with no reset time | Rings, with **Resume** and **Redo leg**. |
| idle (or ended) with its leg unfinished, 3 min past its last answer | Nudges it, twice at most, with what is left and how to finish or give up; then rings, with **Nudge** and **Redo leg**. |
| waiting on a person | It is answered on its card, or gone around (**How a waiting session is answered**). A permission prompt rings only once it is 2 min 30 s old. |
| failed, or never showed up 3 min after its start | Rings, with **Redo leg**. |

A permission prompt may end with nobody there: Claude Code's built-in safety check denies its own prompt after 2 minutes
(measured 120.0 s on 2.1.358) and the worker goes on. A prompt of an ask rule has no such limit, and the
PermissionRequest hook does not say which kind it is, so every permission prompt gets the same patience
(`LegWatch.PromptPatience`): a younger one raises no card and starts no investigator, and the card for one that outlasted
it says how long it has stood. A question to the person rings at the first look.

Each nudge and resume is a Handled card. The watch's cards close by themselves once the worker works again, and a
go-around or a finished leg closes every card about the leg. What it resumed and nudged is kept in memory, so a node
restarted mid-flight may nudge a worker once more than it would have: a turn, never a stall.

The GUI's rail opens the **Flights** page (Ctrl+4): each flight's code, title, repo and issue, state (held: waiting
for which), legs (how many done, which flying), branch and sessions. As the window narrows it drops Sessions, then Branch.

**A session's transcript** opens in place of the table: double-click its row, press Enter on it, or **Open transcript**
in the header. It shows what was asked, what the assistant said, and each tool call in a line with what it gave back
folded under it to its first lines (**+N lines** opens the rest). What the assistant wrote, its thinking and a
subagent's report read as Markdown (DIR.Lib's `Layout.Builder.Markdown`): headings, lists, tables, code and links,
wrapped at the pane's width; a web link opens in the browser, and of any other the window says that nothing was opened. A dot gives the call's state: green done, red failed
or refused, amber running, grey cut off by the session ending. A refused call says what refused it (auto mode and its
reason, a safety check, don't-ask mode, a permission rule, or you) with the command and **Copy the command**. Prompts
read as a person says them: Claude Code's reminders left out, a background task finishing or a command's output as a
dim note, a slash command as typed, a subagent's hand-back under its name. It follows the session live, pinned to its
end until you scroll up, when **Jump to end** follows it again; the header says whether the session is live or ended,
and the say bar stays under it. What you said while the session was busy shows last, dim, as **queued**, until the
session reads it at its next step. A card about a leg's worker (stalled, idle, past its budget) has **Its
transcript**: the worker's transcript from the moment the card was raised, that entry marked, until **Jump to end**.
Escape, or **← Back**, goes back to where it was opened from. The node reads each transcript on from where its last read stopped
(`GET /api/v1/sessions/<id>/transcript?after=<n>`, a grant's on the LAN).

**Subagents.** A session that started subagents says how many under its name (**▸ 2 subagents, 1 working**); a click
there, or Right on the selected row, lists them under it (Left puts them away): each one's type, what it was asked, and
whether it is working or done, from Claude Code's record of it (`agent-<id>.meta.json`) and its hand-back. A click on
one opens its own transcript (`…/transcript?agent=<id>`, only an id the row lists). In a transcript, chips go between
the session's own and each subagent's, and the call that started a subagent, or its hand-back, leads to it.

Ended sessions can be put away: **Archive** on a selected ended row, **Archive ended (N)** in the Sessions header for
all of them, and **Show archived** to list them again (with **Restore**). An archived session is only left out of the
lists; it stays a row until the node forgets it as any ended one (24 h after it ended, however often the node restarts
since; a session something still waits on stays as long as that does: a flight in the air, a PR review's fixer, the owner of a job
that is open or not yet told, or a design's designer), and one that runs again is back by itself.

**What leaves the live state.** The node's state, its snapshot and each client's copy hold what is in play. What is finished leaves in
batches (`RetentionSweep`), each row on disk before the event that drops it:

| What | When | Where it is then |
|---|---|---|
| An ended job, a closed card | `forget-ended-after` (3 days) after it ended; one of a flight still in the state stays | `jobs/<id>.row.json` and `cards/<month>.jsonl`, read by `pilot job <id>` and `pilot card show <id>` |
| A closed PR review | the same setting, once its PR is not open and nothing may act on it: no fixer, no work a fixer left, no claim, no open card. The newest review of each repo stays, since it is what keeps the repo read | `pr-reviews/<owner>/<name>-<n>.json`, read whenever that PR's review is asked for. It comes back, with its rounds, when the PR is open again |
| A landed flight, with its legs and cards | `archive-landed-after` (3 days) after it landed | the archive, read by `pilot status --archived` |

**New flight**, in the Flights header, is the way to start one without typing: pick the repos (in the order their
flights land, a library before the app that takes it), an open issue in each, and Create. Each repo gets a flight on its
issue, waiting for the one before it, and a planner; its card offers the first leg's start. The repos are the git clones
under the node's repo roots (`--repo-root`, `PILOT_REPO_ROOTS`, and the folders the flights' repos sit in), the issues
come through gh, and the TUI has the same wizard.

The **Sessions** page drops Spend, Last response, the archive button and Model as the window narrows (in pilot-tui too), so
the Session column keeps room for the role and the session name.

The **Sessions**, **Jobs**, **Flights**, **Fleet**, **Pull requests** and **Ideas** pages build their header and rows
over one set of columns (`ListTable`, on DIR.Lib's `TableHeader`/`TableRow`), so a drag on the divider between two titles
resizes that column in the header and in every row, and the divider follows the pointer. The fixed columns and the
optional ones (stars capped at their width, which drop on a narrow window) resize; the one that takes the slack takes the
difference. An optional column drops below the width it was dragged to as the window narrows, as a restored one does,
and a drag never widens one past the room the page has, so a drag of N units follows from about N units of slack
(on Sessions, every divider follows 30 from about 1400 wide). Grips are drawn on drawn columns only. The divider between
the slack column that drops (What, on Flights) and an optional one has no grip, and a fixed column beside it is held to
leave every star its width, so no drag takes it away. The untitled action column has no grip, and a width saved under
no title is ignored. The dragged widths are kept by column title, per page, in
`gui-settings.json` beside the node's data folder (`%LOCALAPPDATA%\pilot2`), written a moment after the drag settles and
when the window closes; a missing or unreadable file means the defaults. pilot-tui does not keep them.

Every page is laid out by the layout engine, never by hand: rows size to their content, a column that cannot have its
whole width collapses (`CollapseBelow`), and nothing multiplies by the DPI or measures a width to choose what to show.
`LayoutDrivenTests` reads the views' sources and fails on a computed size, a hand-applied DPI or a width breakpoint, as
tianwen's own checks do.

Holding pattern (#1338): a review that passes with Not blocking notes holds the flight. A finished leg the hold waits on (review-notes
or another name) that leaves the reviewed head, with a report that leaves no note unmade, ends the hold at once: the release raises
the PR-ready card, titled ready to merge, and the node merges from it (#1400: a holding flight with unmade notes has no PR-ready card, not
at the pass, not between review-notes rounds, not at the cap; the hold's wait on its review-notes leg is a Handled line). A leg that moved the head ends the hold through a push and a review runs on the new head.
The review-notes cap counts the legs in a row since the flight's last review pass with no notes, so a clean pass resets it, and leg names keep counting over the flight's life (#1560).
A hold with no leg on the way always has an open card: the cap's card, else a notes-unmade Ring card. The release by a leg's report needs
that report to answer every note (an `## Earlier points` row per point id, as a review round's answers); a report that answers some leaves
the hold, and the notes-unmade card asks about the rest.
The review-notes leg names each note by its point id (`R1.2: <note>`) and its report answers each with a row under `## Earlier points`, `| R1.2 | addressed | file:line |` or `| R1.2 | deferred | another repo: why |` (#1408); a finish done of it that leaves one of the last passed round's notes without an end is refused, naming the ids and the row form, and the leg stays flying.
`pilot flight note-end <code> <id> <not work|addressed> <evidence...>` (#1664) ends one not-blocking note of the last passed round with evidence, without the owner's word: the investigator, the watchtower, a leg's worker or reviewer and the person may; any session with a passed review may end a note with evidence. It refuses an unknown or blocking id, an end other than `not work` or `addressed`, `addressed` with no where (file:line, a commit, a leg or a job id) and empty evidence; it writes the answer into the round (the caller in its detail) and releases the hold once no note is unmade, closing the notes-unmade card.
While the fresh review of a moved head is due (its reviewer is being started, or the plane is past the reviewed head) the hold is not settled (#1410): no leg, no card, no release; the fresh review answers the notes.
The hold ends when the fresh reviewer starts on a head past the last round's, even if a start held by the 5-hour window or by admission let the review go meanwhile (#1468). The holding-timeout card stays quiet while the fresh review waits to start (every leg done, no review, the window or a slot holds the reviewer), and while the CI stop (`Ci.CappedWhy`) or an open review-notes-cap card already asks the owner; an open timeout card is closed naming that. It also stays quiet while the start gate holds the hold's own leg's start (#2075, asked read-only), the bound counting from when the gate lets go. That time is kept in memory, so for `PrChecks.RestartGrace` (two minutes) after a node start a Planned leg's hold rings nothing, which gives the sweep time to start a leg whose gate let go while the node was down. A timeout card raised for an earlier hold is closed when a verdict replaces the hold with a fresh one.
A review dropped because the flight changed while it started keeps the earlier review and is started again by the next look (#1408); a review-notes leg planned meanwhile is removed by the node when the start records, the fresh review answering its notes (#1410).
A review-notes leg the owner removes during a hold is not planned again for the same notes in that hold (#1408): the hold records the removed notes' ids (`FlightHolding.RemovedNotes`) and the notes-unmade card asks instead (plan a leg by hand, or clear the hold); a note not among them, or a new hold from a new pass, plans as before.

A review's fix keeps the repo's turn (#2134). From a verdict that asks for changes, or a pass with Not blocking notes, until the worker of its fix has started, the flight keeps the turn of its repo: no other flight's leg starts while the verdict is written on GitHub or while the review-notes leg is planned and validated. The review row carries it (`ReviewRow.FixDue`), written with the verdict, so a peer reads it from the flight's row, and another flight's wait says `its review's fix starts next`. The order is: a flight with a leg, a planner or a review running; then the flight whose fix is due (of several, the first in the queue's order); then the queue's order. Waiting for an Opus slot, for memory or for the 5-hour window keeps the turn. It is kept only while the node itself brings the fix, so each of these ends it: the worker started or failed to start; a review-changes, review-loop, review-notes-cap or notes-unmade card; the Ring card for a validator that will not answer (two starts with no first turn, or stopped without an answer; a validator the node only told once, or started again by itself, keeps the turn); a latched step; a no-go; a leg held for a package, an unblocker or a follow-up; the review-notes leg removed or the hold cleared; a pause or outage of GitHub that keeps the leg from being planned (planning it later keeps the turn again). A flight the owner holds, one with a question open, or one waiting for another flight takes no turn. A flight with an overlap card open takes none for a review-notes leg; after a verdict that asks for changes it keeps the turn. A node restarted between the verdict and the round holds the repo for nobody: its first sweep raises the findings card, or the hold's settling plans the review-notes leg. A round for failed checks or a conflict follows no verdict and takes its turn by the order as before.

The restore sweep (#1338): a flight with every leg done, a passed review at its PR head and no merge card gets its PR-ready card at every
look. A restore that fails (gh could not reach api.github.com, any exception) is logged, marks the PR due so the next look reads it
afresh, and is tried again at the next look. Past `PrChecks.HoldingBound` of failing, one Ring card (`pr-ready-restore-failed`) names the
error; it closes when the restore works or the flight leaves that state (a queued PR included). A holding flight with unmade notes is left
to the settle (#1400): the sweep raises it no card and no restored line, and only hands its notes to the next review-notes leg or the cap or
notes-unmade card. The holding-timeout card still rings past `HoldingBound` and merges the reviewed head. A Keep waiting is read back from the card in the store, so a node restart does not ring the hold again inside `HoldingBound` of the answer (#2076). A card the node closed itself is no answer.

## Designs

A design (`DSN-<n>`) is a prototype of DIR.Lib screens the owner briefs, kept in versions under `<data>/designs/DSN-<n>/`:
`pilot design new`, `brief`, `draft`, `check`, `render`, `publish`, `show`, `terminals`, and `pilot designs`. The node is the one
writer; `check` and `render` load the draft's `prototype.json` with DIR.Lib's `Prototype`.

**Two id shapes (#1502).** A design with a repo is named `<PREFIX>-DSN<n>` (`TIA-DSN3`, `PIL-DSN1`): the repo's prefix, `DSN` and a number
that counts per repo. The node mints it from GitHub, so two nodes never take the same one: the next number after the highest any node
has written on the repo's `pilot: design` issues (open and closed), claimed by the design's own issue; the sync sweep mints it for a
design that was made before, or while GitHub could not answer. The number counts across every prefix written on the repo's design
issues, because the prefix is worked out per node (`DesignSync.PrefixOf`, from that node's own flights of the repo) and two nodes can
give one repo different prefixes; the ids they mint still never repeat. A repo whose prefix is `GH` reads as `GH-DSN3`, repo-relative:
`DesignIdText.TryParse` reads that shape before the mirror's `GH-<owner>-<repo>-<n>`, which always has an owner and a repo. The mint
reads every state's list of the repo's design issues, up to 5000 (gh pages it); a list that fills that bound is refused, not read
short, and the design waits under its local key. A build of a design that cannot be minted (its issue held, issues off, or GitHub
failing) files under the local key and logs which case it was. A lookup by a repo-relative id (`DesignStore.FindByRepoId`) reads
every design's record each time, with no index: a node holds tens of designs, and the record stays the one source. A design with no repo stays `DSN-<n>`, which is also every design's
local key: the folder `<data>/designs/DSN-<n>/` and the id older records, links and flights name. The CLI, the MCP tools and
`pilot://designs/{id}` URIs, and the Designs page take either shape on the node that holds the design and show the repo-relative id
where it has one (`pilot design show` prints `TIA-DSN3 (DSN-1 on SE1)`). A `TIA-DSN3` that this node does not hold is asked of the
other nodes this machine holds grants for, and the answer names the node that has it, and any that did not answer; a bare `DSN-<n>`
is never asked elsewhere, since it means another design on another node. A design with no repo, which exists on one node only, says its node
wherever it is listed, beside a mirrored design or not. A card's id (`TIA2123c1`) is a different shape on purpose: the flight code ends in digits that part it from the
`c`, while a design id has only the repo's letters, so the dash (`TIA-DSN3`, never `TIADSN3`) parts them.

**The Designs page reads every node (PIL1164).** A design lives on the node that made it until it is published with a repo: a published
version goes to its GitHub issue and `docs/designs/<n>` on the default branch, ids come from the repo, and every node mirrors them, so only a
design with no repo lives on one node, and the page says which. The window reads `designs` from this node and from each node it holds a grant
for, each at its own pace (15 s), and merges them into one list, newest first, one row per design: a design listed by its maker and by a mirror
is one row (the maker's while it answers, else a mirror's from a node that answers, else the maker's as last read). Each row names its node, and
a node pill narrows the list as on Flights; starting a design stays on this window's node. A node that is away, no longer lets this machine in (the
page offers **Pair**), is too old for the verb or was never read is said on the page, never shown as "No designs yet", and its designs stay
listed as last read, marked so. Another node's design is opened from its files, fetched with `design-files` into `gui-designs` beside
`gui-settings.json` (by node, then id) and kept 30 days; a version never changes, so it is fetched once, and the draft is asked with the hash held.
A design is named in the window by its line's key: the bare id for this window's node, `<node key>/<id>` for another's. That key names the open
design, its chat and its commands, and keys the sizes a person chose per design in `gui-settings.json`, so a file saved before the fleet is read
keeps its meaning with no migration. Everything else that looks a design up by its id asks which node: the toast of a published version
(one per design, naming its node, a click opening that node's design; a node answering for the first time or a row changing between the maker's and
a mirror's raises none), a flight's "DSN-3 is now v4" notice and "built in v3 (PIL1185)" (a flight is compared with its own node's design where it
names the local key, with any node's where it names the repo-relative id, `DesignMatch`), while the Ideas page and its Link a design stay this node's.

**Designs and ideas (PIL1185).** A design and an idea are linked many to many with `pilot design link DSN-<n> <idea>` and
`pilot design unlink`; each shows the other on its page. A flight planned from a linked idea is built to its designs, and the
PR body carries a Designs section naming each version. `pilot flight replan-design` moves a flight to a design's newer
published version: its recorded version and prototype hash change, the issue is told, and a fresh planner starts.

**Where a published version goes (pilot#1782).** Each published version is one commit that writes `docs/designs/<issue>/`
(the issue is the design's own, since a DSN id repeats across nodes) and nothing else, its message the version's why, on the
branch `designs/<issue>`, which is made from the default branch. The design's PR from that branch into the default branch is
opened by the first version; each version published while it is open is one more commit on it, and one published after it merged
or closed starts the branch again from the default branch and opens a new PR. So a design reaches the default branch, beside the
code, the way any change does, and the owner merges it. The issue's block links the version's commit, which GitHub keeps once the
PR is gone (the PR's own ref holds it), and its meta line names that commit and folder, where another node reads the files. A
version over the size limits below is not written: its line says so (`DesignSyncText.Oversized`), and a smaller version published
after it is sent while the big one is passed over. Before pilot#1782 a version went to an orphan branch `design/<issue>`, and
one left there is moved once by hand (pilot#1786) in three steps. First, a PR commits the branch's files unchanged to
`docs/designs/<issue>/` and nothing else. Second, once it merges, the issue's block links each render as
`https://github.com/<owner>/<repo>/blob/<merge sha>/docs/designs/<issue>/renders/<x>.png?raw=true` and its meta line gains the
keys `commit` (the merge sha) and `folder` (`docs/designs/<issue>`), as SharpAstro/tianwen#1640's block shows. Third, the
branch is deleted. Another node still reads a design whose meta line names no commit from its branch, so that fallback stays
for any such branch that turns up. tianwen's `design/1640` moved in SharpAstro/tianwen#2712, and pdf-viewer's `design/530`
moves by DrawboardLtd/vulkan-pdf-viewer#688.

**Where a built design lives (PIL1208).** When a flight builds a version, the node commits that version's files under
`docs/designs/<issue>/` in the flight's repo as well, so they land with the flight whether or not the design's PR has merged.
When both hold the same version they write the same files; when the design's PR holds a newer version than the flight built,
whichever of the two merges second meets a conflict in that folder. A render over 500 KB, or a version over 3 MB in all, is not committed, whether or not the
version was published (a first version over a limit never is, so its design has no issue yet); the PR says so and one card offers
placing again, which places a smaller version once the flight is moved to it with `pilot flight replan-design`. Once the flight merges, the design issue and the PR's Designs section link the folder at the merge commit (a
permalink), each link is checked, and an orphan branch `design/<issue>` left from before pilot#1782 is deleted, unless a newer
version that has not been built is published (its block keeps its own links). `pilot design show` prints `built: <owner/repo> docs/designs/<n> at <short sha>, v<k>`
and the Designs page shows the same text as its `Built:` line, both from `DesignSyncText.BuiltPlace`; a design with no landed
placed build shows neither.

**Terminal targets (PIL1098).** A design can name terminal sizes among its targets, each `<cols>x<rows>`:
`pilot design new --terminal 80x24 --terminal 160x44 -- <brief>` sets them, `pilot design terminals DSN-1 80x24 100x30` replaces
them and `pilot design terminals DSN-1` with no size clears them (`design_terminals` over MCP). `DesignRow.Terminals` holds them
(defaulted, so a record an older release wrote has none); `DesignTerminals.Standard` in Pilot.Contracts names the standard sizes,
80x24, 100x30, 160x44 and 250x60, the sizes of `TerminalWireframeSweepTests`, and a test holds the list to the sweep (`--filter FullyQualifiedName~TerminalWireframeSweep` runs the terminal sweep only, `~WireframeSweep` both the pixel and the terminal sweep, and `SweepNamesTests` fails on a sweep class either term would miss). A design with
no terminal target checks and renders exactly as before.

**The designer's life (PIL1159).** A designer's turn ends with the session idle, not stopped: it stays up so the owner's next words
are a warm turn. The node setting `designer-keep` (minutes, 0 to 1440, 30 by default, 0 ends it at once; `NodeSettings.DesignerKeepKey`,
read at each sweep so a saved value counts) is how long it stays up after its last turn (`DesignRow.DesignerIdleSince`, set when the
sweep sees the turn done). Past it, `Designers.SweepAsync` ends the session through the node's own stop path
(`IWorkerLauncher.StopAsync` with `SessionEndReasons.DesignerIdle`, recorded in the session ledger); the design's state stays `idle`.
The next brief piece resumes the ended session with its context through the node's say path, which resumes an ended session. A
designer that is working is never ended, and a designer never stops itself (the brief says so).

- **Check.** After the pixel check at `DesignSizes`, each screen (and each of its state variants, as the pixel check draws them) is
  arranged and painted in cells at each terminal size and judged by Console.Lib's `CellWireframe.CheckCells`. A finding is a line
  naming the size, `<screen> | 80x24 cells | <rule>: <message>`, where a pixel finding reads `<screen> | <width>x<height> | ...`.
  Publish refuses a draft with any such line, as it does a pixel finding.
- **Render.** Besides `<screen>.png` at the design size, each screen at each terminal size is written as
  `<screen>.<cols>x<rows>.txt` (the cells' rows as text, trailing spaces trimmed, trailing blank rows dropped) and
  `<screen>.<cols>x<rows>.png` (the same cells drawn as a grid, every cell 8 by 16 pixels, in DejaVu Sans Mono). A render clears
  the earlier `.png` and `.txt` files first and rewrites `render.json`, the stamp publish compares with the draft; publish still
  copies the `<screen>.png` of each screen into the version. A screen's id is part of those names, so one that is no plain file name
  (it has a path separator, `..` or a character that a file name cannot have) does not load, and a page shows no render for it.
- **Renders as bytes (PIL1186).** The `design-renders` verb (`pilot design renders <design> [--version N] [--draft] [--screen id]
  [--size s]`) answers with the render PNGs themselves, not paths, so a session on another machine sees them: one picture per
  screen and size asked for, each with a line naming design, version (or draft), screen, size and the prototype hash it was drawn
  from. No screen gives the entry screen and names the others. `DesignRenderCaps` limits a call to 4 pictures, 3 MB and 1600 px on
  the longest side; a larger picture is scaled down with SharpAstro.Png and says "scaled from WxH". A draft whose renders are older
  than its `prototype.json` is answered as stale, not refused. `--output-format rich` draws the pictures in the terminal;
  `markdown` writes the bytes into a scratch folder (`pilot-renders/<design>/`, names made path-safe; see Output formats) and emits `![line](path)` per picture.
- **Looking at a design from another machine (PIL1186).** A session on another machine, claude.ai or a phone cannot open the
  node's paths, so over MCP it calls `design_renders` (`design`, optional `version`, `draft`, `screen`, `size`). The answer is
  image content (`type: image`, base64 PNG, `mimeType: image/png`), one per picture, each beside its text line (the text part then holds only
  what those lines do not: the screens not sent, a stale note and any cap note); the caps above apply per call, so ask for another `screen` to see more.
  Add `node` (a name such as DE1, a host or host:port, as the nodes tool lists them) to read another node's designs: the bytes
  travel from that node over the same connection, not a path. `design_show` ends with a line pointing to `design_renders`.
  The command tree hands pictures to its host through `PictureSink` (null for the CLI, which prints lines and, with
  `--output-format rich`, draws them); `McpServer` collects them into `McpContent` items. `DesignRendersMcpTests` covers the
  in-process server, a granted second node and a real `pilot mcp` process over stdio.
- **Files as bytes (PIL1164).** The read-only `design-files` verb (`design-files design/<id> [version|draft] [held hash]`) answers with the files of a version
  (the current one by default) or of the draft as relative paths (with `/`) and bytes, plus one SHA-256 over the sorted paths and bytes, so a window on another
  machine can play a design it has no folder for; asked with the hash it already holds it answers `Unchanged` with no bytes. Only paths `DesignPaths.IsVersionFile`
  allows are sent, the draft without renders, and `DesignFileCaps` leaves renders past 64 files or 8 MB out and names them, never the document, prototype or screens. Renders left out are not asked for again: a version is fetched once and kept 30 days, so those renders stay missing in another node's copy.
  `design-show`'s `Folder` and `DraftFolder` paths are only for a program on that machine.
- **One shared piece.** `src/Pilot.Ui/PrototypeCells.cs` (namespace `Pilot.Cells`, nothing of Pilot.Ui in it) builds a screen's
  tree with `PrototypeTreeBuilder`, arranges it with Console.Lib's `CellMeasureContext.PixelAuthored` and paints it into a
  `CellBuffer`; it exposes the arranged nodes (for `CellLayout.HitTest` and `TextInputs`), the rows as text, the findings, and
  `Draw`, which paints the buffer on any `Renderer<TSurface>` as a grid. Pilot.Ui and Pilot.Node both reference Console.Lib (the
  sibling probe of Pilot.Tui, still SDL free), and the node compiles the same file by a `Compile Include ... Link`, as it links the
  GUI's fonts (`DejaVuSans.ttf` and `DejaVuSansMono.ttf`, with their licences, from `Pilot.Gui/Fonts`). A project that references
  Console.Lib writes `System.Console` for the console, since the `Console` namespace shadows the type.

## Pending reboot (#916)

`pilot node reboot request [why]` turns maintenance mode on, holds every start of the node (`RebootHold`, kept in `<data>/reboot/request.json`
across a node restart) and tells each live node-started session to commit, push and write its state. Each session has its own file, named
by `RebootPrep.KeyOf`: `flight-<code>` for the worker at work on a flight, `flight-<code>-<role>` for its planner, validator or reviewer,
`pr-<repo>-<n>[-<role>]` for a PR reviewer or fixer, `watchtower`, followed by `-reboot-<stamp>.md`; the older `flight-<code>-reboot-…` name is
read as before. A file is taken as in when it has text and its session's turn is over, or at the bound: the setting `reboot-bound` (default 5
minutes, 1 minute to 1 hour, group Machine). What the node takes in it notes with its hash (`RebootFiles`, `<data>/reboot/taken.sha256`), as it does with a
file it writes itself or gets with a flight: a later session is handed such a file only, and only as it was then. One that was changed since briefs nobody, and
the flight's Handled line at `done` says so; any other file in the folder was asked for by nobody. What stood there unread before the node kept that list is named once, on a Handled line as the node starts. The node then ends the session with `SessionMessenger.StopAsync` (its queued jobs stay queued), and
puts back what it held through the owning commander (`LegCommander.RebootSavedAsync`, `PrReviews.RebootSavedAsync`): the leg to Planned with a
`resumed:` report and its ticks, artifacts and go-around count untouched, a validation to be asked again, a flight whose plan is next, a flight
review cleared (its round not counted), a PR review queued again, a fixer due again
(`PrReviewRow.FixerDue`, on the row, so the node that comes up after the reboot starts it) in its worktree with its round not spent. A fixer that pushed as it was
told goes on from the head it pushed; a head someone else pushed is reviewed first, with no card. A leg whose finish the node holds (its check reruns) stays
flying, and the finish ends it after `done`. The telling and each look take turns, and a cancel stops either at its next session. Uncommitted
changes and commits not on origin are read off the lock and said on the status line and in the file; they hold nothing up. `done` and
`cancel` drop the record (a cancel also moves the file of a session still at work to `read/`, as that session goes on); the node's own sweeps then start each session again under the ordinary gates, each brief carrying its file in one
shared section (`Briefs.AppendReboot`, which says that these are the earlier session's words and allow nothing the brief does not), which moves to `read/` once that session started. When the machine booted after the request the
request stands as rebooted: nothing is told or ended and the For-you card offers Resume (done).

Ready also needs every move settled and no job running. Once a flight's sessions are saved, `RebootPrep` moves it through `LegCommander.RebootMoveAsync`
(`MoveAsync` with a `RebootMove`): to any willing node (accept-fleet-flights on, not in maintenance, reachable), one on this node's account too, with
`FlightMove.RebootFiles` (name and text, cut at `MaxBriefText`); the receiver writes them into its own reboot folder before the flight can start and answers
that they are in, and the sender moves its copies to `read/` (an older receiver ignores the member, so the sender keeps them and the status line says so).
A flight that cannot move (no node, a refusal, a node that does not answer within the bound) stays: its reason is on the request's record and one status
line, with no `MoveFailure`, no card and no retry; a move whose outcome is not known is marked `MoveUnknown` with no card and said so; the sweep settles it by asking the other node, and rings only when that node still does not answer once the request is over. A running job has until the
bound to end; one past it is stopped through the launcher's tree end and goes back to Queued in its old place (`JobRow.StoppedForRebootAt`), its owner not
told it failed, its first log kept as `<log>.before-reboot`; a check's waiter stays, so its finish gets the later run's result. A kept job and a benchmark
go the same way and are named in the status; a job that runs on another node is left alone. The headline counts them: `Ready to reboot: 3 moved to DE1, 4 saved here, 0 running`.

The request is on the wire as a row (`RebootRow`, `NodeRow.Reboot` and `NodeInfo.RebootRequest`; null with none and from an older node): phase (`preparing`,
`ready`, `rebooted`), when, who and why, told and saved, jobs running and stopped, the flights moved by node, the ones that stay with the reason, and each
session with its outcome and file. `RebootPrep.Row()` builds it, `NodeRowPublisher` puts it on the stream when it differs (`RebootRow.Same`), and the status line
the CLI prints is `RebootRow.Headline`, so the windows and the CLI cannot disagree. `RebootBand` (Pilot.Ui) is the one component that shows it, in the GUI and the TUI:
on **Home** (above the summary) and **Flights** (under the header) it replaces the maintenance line while a request stands, with the phase in words, its
counts, who asked, when and why, five sessions and how many more (the rest are on the Sessions page), the flights that stay and why, and the phase's button: Cancel while
preparing and when ready, Resume once rebooted, sent as `reboot node cancel|done` through this window's node, working at once and the node's refusal beside it
(`Presses`). The **Fleet** row of a node this user may command offers **Prepare to reboot** beside Put into maintenance, with a confirm step that says what it does
(N sessions are saved and ended, nothing new starts, the node does not reboot the machine) before `reboot node request` is sent; a request on another node shows on
its row with the same Cancel / Resume. The For-you card is only the toast, with the same verbs. The frame fingerprint (`FrameWatch.Header`) counts the band, so a
change of the request repaints an idle page. `RebootBandTests` holds all of it.

## Idle maintenance (#1102)

When the node is running but idle it gets disk space back on a schedule. The sweep starts only when the node has been idle for
`maintenance-idle` (default 15 minutes: no leg flying, no job running or queued, no PR review or fix round live), at most once per
`maintenance-every` (default 24 hours; `off` turns it away). It runs its steps one at a time; each step's child processes start at
the job priority held by Node.Lib's ContainedProcess (it dies with the node), and work arriving cancels the running step within a second (its process tree
ends, the rest do not start). One Handled line says what each step freed, the free space before and after, and what it could not
touch. `pilot node maintenance [--dry-run]` runs it now through the node and prints the same report; `--dry-run` measures and
removes nothing. A dry run started by hand is the exception to the cancelling: legs flying and jobs running or starting neither
refuse nor cancel it, and it runs every step to the end at the job priority (a run that stops early says why on its line, for
example `stopped: job j6410 started`). The report lists, per step, every item with its size and reason, largest first: the first
50, then how many more; `--all` prints every one and `--out <file>` writes the whole list as tab-separated lines (step, item,
bytes, reason). The CLI waits up to 30 minutes for the answer (`MaintenanceListing.Wait`), since a dry run can take minutes on a
large cache. This is not the `maintenance` switch of a reboot (see Settings).

A node's first sweep waits for a look (#1114). While `maintenance-every` has never been set by a person, the idle sweep removes
nothing: once idle, the node runs a dry run and raises one For-you card (`maintenance-first-run`) with its totals and the five
largest items per step. **Run on schedule** saves `maintenance-every` as `1d`, so the schedule applies from then on; **Keep off**
saves it as `off`. The card is looked up by kind among the open cards, so a later tick or a restart raises no second, and the
node's own sweep never presses either choice, and an assistant's press runs directly. A node where a person has set `maintenance-every` (either value) never gets the card.

The steps:

- **git** and **lfs**: for each tracked repo, `git config --local gc.auto 0`, `git worktree prune`, `git fetch --prune`,
  `git gc --prune=<N>.days.ago` (never `--aggressive`, nothing that rewrites refs; N is the `git-prune-days` setting, 1 by default, at
  least 1) and, where the repo uses LFS, `git lfs prune`. A squash-merged landed branch leaves every one of its commits unreachable, so
  git's own two-week keep piled up thousands of loose objects and every fetch warned "too many unreachable loose objects"; gc.auto is
  set to 0 so a fetch starts no auto gc, because the node collects the repo itself on this schedule. That setting is permanent (it also
  covers the pack-count limit): if `maintenance` is turned off, or a repo is skipped for good as busy, nothing collects that repo until
  the sweep runs there again, and `gc.auto` is not restored. A repo is skipped while a flight of it has a plane with a
  live session or a running or queued job. Freed bytes are the `.git` folder's size before and after.
  The short age runs in a repo only while none of three conditions holds; otherwise that repo's gc runs at git's safe
  `--prune=2.weeks.ago`, and the run's note and the dry run's kept reasons say `short prune skipped: <why>`: (1) a flight of the
  repo that is not landed has a leg flying, or a running or queued job sits in the repo or its planes; (2) a live session of any
  role (a hand-started one included) has its cwd inside the repo, planes under `.claude/worktrees` being inside it; (3) the local
  time is outside `maintenance-prune-hours` (like `22-06` or `22:30-06:00`, may wrap midnight, `off` clears; unset by default).
  The window is off by default because (1) and (2) already protect a running plane and the one-day age already keeps every
  object younger than a day, so a window only adds a rule for the person who wants the short prune at night alone.
- **packages**: NuGet package versions in the global packages folder (`NUGET_PACKAGES`, else `~/.nuget/packages`) that nothing in use
  restores and that have not been read for `package-age-days` (default 14). In use is read from files: every package and version in each
  `project.assets.json` under the tracked repos, their sibling clones (one level under the same parent folders) and the planes of flights not landed, plus the pins read with git from the head of each
  open PR's branch; the PRs are those of the repo origin names, never of an upstream remote. The newest version of every package is always
  kept, and a branch that cannot be read keeps what it might need. A project or props file that is not valid XML is named in the note and
  passed over, as MSBuild cannot load it either.
- **jobs**: the Claude transcript folders under `~/.claude/projects` of archived flights' planes. A folder goes when its flight is
  archived, its newest write is older than `scratch-days`, no live session has a cwd inside the plane, and it holds no `memory/`
  folder. The folders under `~/.claude/jobs` are not this step's: the job sweep (`claude stop` and `claude rm`) owns them and
  removes the jobs pilot started once their session ended; the rest belong to sessions pilot did not start, and the disk sweep
  takes only a job's `tmp`.

It never touches hibernate or page files, shadow copies, WSL or Docker disks, or anything outside the node's repos, store and
caches. A folder that cannot be deleted now (held open) is left and named in the step's note; the next run tries it again. Every child process of a step (git, gh, fsutil) starts through one helper at the job priority (`job-priority`) held by Node.Lib's ContainedProcess (it dies with the node). When free space falls below
`disk-alert-gb`, the disk-low card says when the last maintenance run happened, what each step freed and what it could not touch; with
no run yet it says so and names `pilot node maintenance --dry-run`. The card closes only once free space is the alert plus a margin (a tenth of the alert, at least 1 GB), and a dip below the alert within a day of the node closing it reopens that same card with words saying it is the same shortage; a person's dismissal holds for the day whatever the free size.

### Claude Code session scratch (#2146)

Claude Code keeps a scratchpad per session under `<temp>/claude`, in two layouts: `<project>/<session id>`, whose folder names its
owner, and `s/<digits>/scratchpad`, whose owner is written only in that session's own transcript (the `scratchpadDirectory` of its
`environment` attachment, looked for in the first 4 MiB). `SessionScratch` reads both and follows no link.

- **Deleted** by the disk sweep (not by idle maintenance): the folder of an ended session pilot itself started, at once when its
  flight has landed, else once nothing was written in it for `scratch-days`. A folder with a live or resumable owner, an owner
  pilot did not start, or no known owner stays. So does every `s/<digits>` folder while a transcript, or a folder of them, cannot
  be read: an owner may be missing.
- **Only named**: the disk-low card lists the big ones of ended sessions beside its other items, sized by unique bytes. A session
  you started is "scratch of your ended session <id>" and its full path is in the card's detail: the node never deletes it, so
  look inside and delete the folder by hand. A big `s/<digits>` folder that no transcript claims is "scratch of a session not
  known", once it is as old as `scratch-days`. A session with no row and no known end counts as ended after a day without a write.

The card looks only while free space is below the alert and no dismissal holds, and only when `<temp>/claude` is on the card's
drive. It says the space is used outside pilot only when that folder was read or is not there, and no big folder in it was left
out as still running or written too recently. When a folder or a transcript cannot be read the card says so, beside its list too;
a folder read only in part is listed as "at least" its size, and an `s/<digits>` folder whose owners were not all read is not listed.

## Repo status

`RepoWatch` keeps a `RepoStatus` for every repo `RepoCatalog` lists (the clones under the roots; a repo's flight count is live plus archived flights, and `Tracked` is what `RepoCatalog.Tracked()` says or, once read, a flight's worktree or open PR; the seed reads no worktree or PR and holds the catalog's answer alone, so a repo with no GitHub origin seeds untracked even with flights until its first read adds a flight's worktree or open PR, PIL1774), so the Repos tab and
`pilot repos` never wait on git or gh. Per repo it holds the remote's default branch (`origin/HEAD`, as last fetched; the
node fetches nothing here), the main checkout's branch, whether it is dirty (the planes under `.claude/worktrees` do not
count) and how far HEAD is ahead of and behind `origin/<default>`; its other worktrees (path, branch, the flight whose plane
it is by the plane's path, dirty, and the diff against `origin/<default>` as files, lines added and lines removed, three-dot
as a PR shows it); and its open PRs from the pull request watch's row when it is fresh enough (4 minutes for a repo a flight flies in, 18 for any other; an explicit refresh takes it only within 5 seconds) and from one `gh pr list` call otherwise (number, title, head, draft or ready, checks as
`passing`/`pending`/`failing`, and the flight whose branch it is).

A repo is **tracked** when a flight has flown in it (landed ones included) or it holds a worktree or an open PR of a flight;
every other repo under the roots is kept with `Tracked: false`, so a client shows either. A git or gh call that fails
leaves its part empty and adds a note to the repo's `Errors`; the rest of the status stands. A repo whose read throws keeps its last good row, with its `UpdatedAt` and `GitHubReadAt` as they were and one `not read: <why>` line in `Errors`, replaced on each failing pass; with no good row it is an unread row with that line. Every other repo is read (#2090), and a repo that failed is read again on the next pass.

A whole pass that throws (the catalog, the tracked list, the row write) keeps the last good rows and their `ReadAt`, and puts why and since when on the row (`ReposRow.Failing`), once per change of reason. `GET /api/v1/repos/status` then answers those rows instead of failing (it fails only when there is no row at all), and `pilot repos` prints first how old the last good read is and why the reads since failed. The next good read clears it.

A read that fails the same way (what was read, exception type and message) three times in a row (the pass, one repo's read, or the ask of the peers) raises one For you card (`repo-watch`) naming everything that keeps failing, updated when that changes; a dismissal holds for that cause. The next pass with nothing failing closes it, also a card raised before a restart. The counts are kept in memory. The first failure of a run writes the whole exception to the node log, a repeat only its message. A git or gh call that fails and is noted in a repo's `Errors` (GitHub offline, a limit) is not counted: it has its own cards.

Background gh calls that spend GraphQL points run at most two at a time (`GhCallGate`, #1503): GitHub's secondary limit punishes concurrency, and refused the node with thousands of points left. A slot is held for the whole gh run; a command's own call is never held behind the cap, and neither is the budget probe.

The GitHub half of a repo with no flight of this node in the air is read on its own **phase** of the `QuietPasses` (3) cycle (#1503): the phase is a fixed FNV-1a of the repo's GitHub name (`RepoWatch.PhaseOf`, never `string.GetHashCode`), so it is the same on every pass and every restart, and a pass reads about a third of the quiet repos instead of all of them at once. A repo is read earlier only when it has no kept read (never read, or the last read failed) or its kept read is past `KeptLongest` times the cycle (18 minutes); a repo a flight of this node flies in is read every pass, and an explicit refresh reads every repo and is no pass of the cycle.

One node reads a repo's GitHub half and the others use its read (#1503), beside the #834 PR share and with the same reader: among this node and the machines of its fleet whose PR rows (`PeerPullRequests`) say they track the repo, the one flying a flight in it first, else the lowest machine name (`ReadShare.Reader`, shared with `PrReadShare`). Before a pass's per-repo reads, `RepoWatch` asks each peer that is the reader of repos due this pass once, for all of them, in parallel within `AskBudget` (8 s), on the grant-read route `/api/v1/repos/github` (wire 42); the answer is the peer's last whole read (`RepoGitHubRead`). A usable read (`RepoReadShare.Usable`) is used exactly as the node's own: its ideas, milestones and issue rows, `OpenIssuesOf`, the hold, closed-issue and node-label sweeps, the IssuesOff record; no gh call is made for it (a hold is put on a flight or taken off it only after this node's own read of that one issue), and the kept raw read keeps the reader and its times, so it is never passed on as fresher than it is. A read is usable when it is of the repo asked, younger than this node's bound (a repo this node flies in: one pass plus the live interval; any other: `Interval` x `QuietPasses` x `KeptLongest`), newer than this node's own last whole read, and its priorities were read no earlier than the last priority set on this node (`PriorityReadCache.LastDropAt`). This node reads the repo itself when it is the reader, when the peer has no PR row (away, stream down), when the peer fails, is slow, answers none or 404 (an older node) or lacks the repo, when the read is unusable by the above, and on an explicit refresh. A failed or slow peer is one line on the node log. Two clones of one GitHub repo are one question to the peers, and the answer serves both rows; a priority set in either clone makes the peer's read unusable. An ask that throws altogether is one log line, and the pass reads the repos here.

Every whole GitHub read is stamped on the repo's row (`RepoStatus.GitHubReadAt`, nullable, carried on the passes that serve it). A restart (every beta update restarts the node) seeds the kept reads from the restored row's PRs and ideas, aged from `GitHubReadAt`, never from the row's `UpdatedAt`, so its first pass reads only the repos due on its phase and serves the others from the row; a row with no such time (an older node's) is read. The first pass of a node with no row still reads every repo, once.

`FollowUpSweep` and `DesignSync` count the follow-ups and mirror the designs from the watch's open-issue read, so they wait for `RepoWatch.ReadEveryRepo`: done once the watch has made (or failed) a GitHub read of every tracked repo since it started, at most `QuietPasses` passes (the cycle reads each quiet repo once). They never list a repo the watch is about to read. `FirstPass` is only the first pass having run (NodeHarness waits on it).

The cache is read every three minutes once something has asked (a node nobody asks of reads no repo) and on demand with
`?refresh=true`; one refresh runs at a time, and one asked for while another runs gets that one's result. No model is used.

## The CLI

`pilot` (Pilot.Cli, native AOT) spells the node's commands for the controller, the watchtower, workers and scripts. All three binaries parse their command lines with System.CommandLine, as tianwen's CLI does, so `--help` on any command lists its arguments and options:

```bash
pilot status [--all]                           # flights in the air, their legs and artifacts, and the live sessions; --all adds landed ones
pilot status --output-format markdown          # the same as Markdown (see Output formats)
pilot sessions [--all]                         # the live sessions and those ended in the last 24 hours, then a count of the rest; --all lists every one
pilot session wait <session> [--until blocked|idle|ended] [--timeout <span>]   # holds on the node's event stream until the session is blocked (waiting, or idle after an API error) or idle, then prints its state and last words; replaces polling `pilot sessions`
pilot session interrupt [<session>]                # stops the running turn of a stream session (default the watchtower) as the CLI's Esc does; refused when nothing runs or a stop is already with the claude process
# Ended always ends the wait, and a resumed copy is followed. The default timeout is 10m (30s, 10m, 2h); at it the command exits 4 and names the state it last saw.
pilot repos [--all] [--refresh] [--output-format markdown]   # each tracked repo: branch, worktrees (flight, diff stat) and open PRs; --all adds untracked ones
pilot repos sync [repo]                        # fetch -p --all, then fast-forward each tracked repo's default branch; prints each repo's outcome. With [repo] (its name or path) only that tracked repo is synced and every other main checkout is left as it is; an unknown repo is refused listing the tracked ones
pilot repo setup [--why <text>]                # gets the repo of the current folder (a subfolder or a plane means its main checkout) and this machine ready for pilot; a line per item (present, made, skipped, failed), exit 1 when one failed; outside a git repo it says so and names `pilot repos setup <repo>`
pilot repos setup <repo> [--why <text>]        # the same for a repo the node knows by name, owner/name or path, tracked or not; an unknown one is refused listing the known names
pilot issue create <title> [--body <text>] [--repo <path>]   # a new issue through gh; prints its number
pilot issue priority <issue> <urgent|high|medium|low|none> [--repo <path>]   # the Priority issue field of an open issue, as the Ideas board sets it
pilot flight create <issue> [title…] [--repo <path>] [--anyway] [--unblocks <code>/<leg>] [--after <code>]   # --after: made already held on that flight, so nothing starts until it has landed; labels the issue (or story) `pilot node: <this node>`; refused when it carries another node's, unless --anyway (which comments why)
# The node label's life: put on the item just after a create's reply (off the reply, one repo setup at a time; a create also writes a `timing: create-flight <code> (<total> ms: checkout, item, needs, peers, plane, ...)` node-log line), added to the flight's PR when it opens (never swapped with the `pilot:` state
# labels), taken off the item when the flight lands, lands after its merge or is folded (a failure is said on the landed card), and
# swept off any open GitHub issue no flying or held flight of this node is on (in any clone of the repo) at the next repo look (Shortcut stories: landing only).
# A flight is flown by one node: besides the label, create-flight asks the reachable machines of the fleet (matched by the repo's GitHub
# remote), and one with a not-landed flight on the same issue or branch refuses it naming the peer and its flight ("PIL294 flies #294
# on DE1: fly it there"); --anyway overrides a stale label, never a peer's live flight. plan-flight and start-leg are refused the same
# way, with a Ring card, when a peer flies the flight's branch. An unreachable peer (3 s to answer) or a landed flight does not block.
pilot follow-up <owner/name> --title <t> --body <text> [--package] [--flight <code>]   # (--issue <n> --point <key> instead of --title/--body ties an issue already open there; none is opened; on an issue the flight already recorded with no point it records the point on that row, and on a row holding another point it changes nothing and names that point, pilot #1963) an issue in another repo's clone (beside this one or under a repo root) for what the flight cannot do in its own, kept on the flight and listed in status and its PR; in a repo without PILOT.md it is a plain issue that no flight is made for; from a plane it finds the flight; the flight's own repo is refused (see Flights)
pilot flight plan <code>                       # a planner plans the legs from the issue
pilot flight planned <code> [summary…]         # what the planner says when it is done
pilot flight nothing-to-plan <code> [--pr <n> [--commit <sha>]] <evidence…>  # the planner: already done on main (a card asks the person); with --pr the flight waits for that open PR, which holds the whole fix
pilot flight touches <code> <file…>          # the planner's overlap check: the legs' files against every flight in the air on every node and every open PR; fold, connect or parallel each
pilot flight overlap <code> <other> [--pick fold|connect] [--file <path>…] <why…>   # the planner: this flight overlaps <other> (any node); rings a Fold into / Connect to / Plan in parallel card, titled for the pick
pilot flight separate <code> <other>           # plan it in parallel: a fresh planner is started, told the answer
pilot flight connect-overlap <code> <other>    # the answer to connect: held until <other> (any node) lands, a fresh planner is started, told the answer
pilot flight connect <code> <other>            # holds until <other>, a flight of this node or of a reachable one, has landed
pilot flight disconnect <code> <other> [--anyway]   # undoes a connect (this node or a peer): the waits it made go, the flight flies when nothing else holds it, a Handled card says who; an overlap's connect is refused with why, and goes with --anyway (the person's)
pilot flight pr <code> [title…]                # pushes the plane, opens its PR (body: the legs, Closes #<issue>)
pilot flight merge <code> <head> [--method squash|rebase|merge]   # or --squash, --rebase, --merge
pilot flight land <code>
pilot leg plan <code> <name> --goal … --done-when … [--check …] [--ci-differs …] [--whole-suite …] [--new-tests …] [--replaces <old>] [--budget …] [--model …] [--effort …] [--item …]…
pilot leg remove <code> <leg> [why…]           # takes a planned leg out of the flight
pilot leg start <code> <leg>
pilot leg validate go|no-go [report…]          # a leg's validator, from its plane (--leg <code>/<leg> elsewhere)
pilot leg finish done|failed|accepted|retired [report…] [--why …] # done: the node reruns the check; --why: the person's words, for accepted from the watchtower
pilot leg wait --for-file <path> [--until <time>] [why…]   # wait on outside work without a job (--leg <code>/<leg> elsewhere)
pilot leg go-around <why…>
pilot review pass|changes <report…>            # a flight's reviewer, from its plane (--flight <code> elsewhere)
pilot review pr <owner>/<repo>#<n>|<url>       # a reviewer on any PR, pinned at its head (see Any PR's review)
pilot review approve|changes|comment <report…> [--finding "<path:line> <body>"]…   # a PR's reviewer, from its worktree (--pr <owner>/<repo>#<n> elsewhere)
pilot check <step numbers or text> [--undo]
pilot artifact <path or URL> [title…]
pilot say <session> <text…>
pilot say-all <text…> [--all] [--role worker|planner|reviewer|fixer|pilot|adHoc|watchtower|validator]… [--flight <code>]… [--repo <name or checkout>]… [--dry-run]
                                               # the same say to each session the filters pick (see Say to all)
pilot compact <session> [focus…]               # an idle background session's /compact, as its next turn (see Compaction)
pilot note <text…>
pilot summary [<code>] [--fresh] [--fleet]     # the kept summary (Needs you, Where it is) with its age, tokens and cost; made when none or --fresh (see The summary)
pilot summarise [<code>]                       # makes a new summary of the flights in play (or one flight) now, with one call of the summary model, never the watchtower; keeps and prints the answer
pilot review-cost [--since <date>] [--until <date>] [--repo <repo>]   # per landed flight: its reviewer sessions (round, model, head) and their tokens, with totals and an average, archived flights included; pilot-node review-cost reads the data folder with no node
pilot update [--check] [--adopt]               # the latest release, installed where the node runs from (see Install and update)
pilot node restart [why…]                      # the node restarts in place once running commands are done (2 minutes at most); jobs carry on and are counted
pilot archive <session> | --ended [--undo]      # put ended sessions away, out of the lists (or back)
pilot run [--timeout 90m] [--cwd <folder>] -- <command…>  # a long run handed to the node as a job (see Jobs)
pilot test [<name>...] [--fail-fast] [--whole-suite <why>]  # CI's test commands for this plane, one job per test project (see Jobs)
pilot build [<project>]                                      # CI's build in CI's folder and configuration, as a job (see Jobs)
pilot git status|diff|log|commit|fetch|merge|sync [...]       # git in this plane, on the flight's branch only (see Jobs, "pilot git")
pilot jobs                                     # the node's jobs, running first
pilot job <id>                                 # one job: its output's path, and while it runs its pid and process tree (on Windows with its job object's members)
pilot job <id> cancel [--force]                # stops it, running or waiting; its owner is told. --force kills the whole tree at once (see Jobs)
pilot job <id> pause [--why <why>]             # freezes a running job's processes; it keeps its slot and its timeout stops
pilot job <id> resume                          # lets a paused job run on
pilot mcp                                      # these commands as an MCP server over stdio (see The MCP server)
```

Inside a plane a leg command names no leg: the flight is the one whose worktree holds the folder, the leg its one
flying, and the command is sent as that leg's worker, so the black box says which worker ticked what. A worker's brief
gives it these commands by the CLI's full path (beside the node, else the source tree's build), with `--node-socket`
when its node is not on the default socket. Exit codes: 0 done, 1 refused by the node (it says why), 2 usage, 3 no node.

### The PR heads file (pr-heads.json)

The node writes the PRs' head branches (open, and merged or closed in the last 7 days) to `pr-heads.json` in its data folder (`%LOCALAPPDATA%\pilot2` by default,
`NodeSocketLocation.DefaultDataFolder`), so the Claude Code status line (sebgod/claude-statusline) finds a session's PR
by reading a file on render, with no `gh` call and no wait on the node. It is the mirror of `rate-limits.json`, which the
status line writes for the node. The file is written after every read of the open PRs (the watch's pace, a refresh, and
the rate-limited read that shows what was held), whole and atomically (a `.tmp` beside it, moved into place). A failed
write is logged (`pull request watch: could not write pr-heads.json: ...`) and never fails the read.

```json
{
  "version": 2,
  "writtenAt": "2026-12-13T08:17:02+00:00",
  "node": "DE1",
  "repos": {
    "SharpAstro/pilot": {
      "readAt": "2026-12-13T08:16:58+00:00",
      "readBy": "DE1",
      "heads": {
        "flight/pil1809": { "number": 1810, "url": "https://github.com/SharpAstro/pilot/pull/1810", "state": "open", "draft": false, "checks": "pending", "label": "Checks running 4/7" },
        "flight/pil1811": { "number": 1815, "url": "https://github.com/SharpAstro/pilot/pull/1815", "state": "merged", "closedAt": "2026-12-12T21:40:11+00:00" }
      }
    },
    "SharpAstro/DIR.Lib": { "readAt": "2026-12-13T08:16:58+00:00", "readBy": "DE1", "heads": {} }
  }
}
```

- `checks` is one of `failing` (a check failed), `pending` (checks running, or a required check still to report),
  `none` (the PR has no checks) and `passing`. `label` is the Pull requests page's chip words.
- `state` is `open`, `merged` or `closed`. An open entry has `draft`, `checks` and `label`; a merged or closed one has `closedAt`
  instead, so the status line finds a branch's merged or closed PR without calling `gh`.
- A head lists its open PR, else its most recently closed one of **the last 7 days** (counted from the write, so an entry ages
  out between reads too). An open PR wins over a closed one, as `gh pr view <branch>` prefers it; between closed PRs from
  one head the most recently closed wins. A PR the node saw merge is written as `merged` by the next write (never as open), and kept so for 10 minutes
  if a lagging search still lists it as open. A repo that was read and has no PR to list is present with an empty `heads`
  object, so a reader tells "no PR" from "not read" (a repo absent).
- `draft` is true while the open PR is a draft (GitHub will not merge it); a draft's `state` is still `open`. It was added
  to version 2 without a bump, since a reader that ignores it reads the entry as it always did.
- A head is a branch of the repo: a PR from a fork is not listed, whatever its branch is called. Two open PRs from one branch (into two bases) keep the most recently updated.
- A reader judges freshness by each repo's `readAt` (a peer may have read the repo: `readBy`), never by the file's
  `writtenAt` or its modified time. `version` rises when a reader of the old shape would misread the new one (2 added `state` and the closed entries: a version-1 reader would take a merged entry for an open one).

#### The live-session read

So the file is fresh for the repos a person is in, the watch also reads **the repos of live interactive sessions** (`LiveSessionRepos`)
every 60 s (`PullRequestWatch.LiveInterval`), apart from the full read, which stays at `pr-watch-idle` (a minute while the Pull
requests page is shown, and then it stamps the live repos itself, so no live read falls due).

- **Which sessions count:** interactive, not gone, Working, or Waiting or Idle with a sign of life in the last 15 minutes. Each one's
  cwd is mapped to its repo's GitHub origin by reading files only (no git process); a linked worktree counts as its main clone, and a
  repo outside the catalog's repo roots (a sebgod/ clone) counts as well. The full read tracks such a repo while a session is active
  there, and drops it at the first full read after the sessions went quiet.
- **One search, however many sessions:** all live repos go in one `OpenPullRequestsInAsync` batch, run under the gh counter scope
  `PullRequestWatch.LiveSessions`. The closed PRs of the last 7 days come in the same GraphQL call as the open ones. It costs about 1 point a read (about 60 points an hour for the whole node; a full read's added points for the closed search are named in its log line), against about 40 points an
  hour per session's repo from the status line's own `gh`, a repo outside the catalog included.
- **Merged into the held row:** the live repos' PRs and stamps (`readAt`, `readBy`) are replaced; every other repo's PRs, stamps and
  errors, and the row's own `ReadAt`, stay as held. A failed search keeps the held row and logs; a rate limit asks nothing more until
  its reset. The log line ends `(live: <repos>; flying: <repos>)`.
- **The idle read is not pushed back:** a live read never moves the full read's pace.

#### The flying repos and RepoWatch's share of the read (#1810)

RepoWatch takes each repo's open PRs from the watch's row (any node's read, within its bound: 4 minutes for a repo this node flies in, `RepoWatch.Interval` plus the live interval, and 18 for any other) and lists a repo itself with `gh pr list`
only when the row has no fresh read of it. Before this, RepoWatch's `gh pr list` cost about 88 calls and points an hour on DE1.

- **The live read covers the repos this node flies in** (`PullRequestWatch.FlyingRepos`) as well as the live sessions' repos, each
  again once its stamp is older than RepoWatch's interval (`PullRequestWatch.FlyingInterval`, set from `RepoWatch.Interval`), in the
  same one search: a read that falls due searches the whole set, since GitHub prices a search by its page, not by its repos.
- **A landed flight takes its repo out of the set;** a live session's repo is still read at `LiveInterval`.
- **The log line names both:** `(live: <repos>; flying: <repos>)`, the flying list being the repos no live session is in. The gh counter
  scope `PullRequestWatch.LiveSessions` counts both.

### The summary

`pilot summary` answers "where are we" in two sections: `## Needs you` (what stays stuck unless the person acts, or the
word *Nothing*) and `## Where it is`. The node makes it from what it holds, as plain records of each flight (legs with
state, checklist and go-arounds, its PR and review, its open cards, the sessions on it) and keeps the latest per scope
with when it was made, its tokens and its cost, on the feed for every client.

**How it is kept current.** While a client is attached (a window, a TUI, a stream), the node remakes the fleet
summary after the fleet changes (30 seconds without a further change, at most one ask in 3 minutes, none during a usage
hold), and keeps the answer. Every summary is one call of the summary model (sonnet unless `set node summary-model` says
otherwise; no tools, no MCP, no saved session), never an ask of the watchtower: summary asks were 96% of what the
watchtower read (400 asks of a median 18k to 19k characters in 26 h, a compaction every 43 minutes; #1412), so none stays
in its long-lived context. With no client attached nothing is asked and nothing is spent. A person can ask at once: the
**Refresh** button on the Summary panel and `pilot summarise` both make one now and replace the kept summary for everyone.
Each call's usage is booked in the spend ledger under the role `summary-call`, so `pilot spend` shows what it costs. When
a call fails, the kept fleet row says so (`SummaryRow.NotFollowing`, `the summary call failed: <why>`) until the next
made summary replaces it.

So `pilot summary` costs nothing when a summary is kept: it prints that one and says its age (`made 5 min ago
(2026-10-28 09:00 UTC) · 1,234 tokens · $0.0021`), and it makes one, as `pilot summarise` does, when there is none yet
or `--fresh` asks. `pilot summary <code>` is the same for one flight.

`--fleet` covers every node this machine holds a grant for (`pilot connect`) as well as this one: the node asks each of
them for its records (`records node`, a read that makes no call and keeps nothing), puts each node's under its own
heading, and makes one call over all of them. A node that cannot be reached or refuses is a line in the records saying
so, never a guess. It is kept as its own scope, beside this node's.

**A session asked "where are we", "what's the state" or "what needs me" should run `pilot summary` (`pilot summary
--fleet` when the question reaches past this node; the MCP tool is `summary`) and quote it, rather than read `pilot
status` and `pilot cards` and put it together itself.** Add `--fresh` only when the kept one is too old for the question.

### The line a flight is doing

Each flight that is being worked on has one short line, written by Haiku, that says what it is doing now (`Writing the
follower tests`). A flight has exactly one plane, so it is also the plane's line. The node makes it from what it holds and
nothing else: the flight's title and place, the leg that flies (goal and checklist with what is ticked), its review's state,
what a session of it waits on, and the last twelve assistant words and tool descriptions of its working session's transcript
(each clipped, tool output left out, all of it under 6,000 characters and marked as material to describe, never as
instructions). The answer must be one line of at most 160 characters; a longer or empty one is refused and the kept line stays
as it was. The line is kept on the flight's row (`FlightRow.Doing`) with when it was written, so `pilot status` prints
`doing: <line> (written 14:05)`, with the day before the time when it was not today, under the flight's plane line and `pilot repos` under the worktree of a flight that has one;
the markdown forms say the same, and a flight with no line prints nothing.

**Where it comes from and when it is refreshed.** `DoingFollower` looks every 5 s, on the node's clock. It is asked only for a
flight that is not landed, folded, moved or on hold and has a leg flying or a planner, worker, reviewer or fixer session working
or waiting, or idle only until a job of its own (queued or running) wakes it, so the line does not blink off while a reviewer
waits for its tests; the line of any other flight is taken off with no call, since nothing is being done there and its place
already says why it waits. The gaps below hold for a flight whose line was taken off and that is picked up again. With no client attached nothing is asked. A change of the flight's steps (place, leg, ticks, review, what is
waited on) is asked for after 30 s without a further change and at most once per 5 minutes per flight; a change of the
transcript alone at most once per 15 minutes. A flight whose kept fingerprints still match is not asked again, also after a
restart. Nothing is asked during a usage hold, one call runs at a time, and a failed call waits for its gap and is never
retried at once.

**What limits its cost.** The `doing-lines-per-hour` setting (group usage, live at once, 0 to 120, 20 unless set) is the most
calls the node makes in any hour; the flight whose line is oldest goes first (one with none before all), so the cap starves
none. A restarted node counts the hour's calls from the spend ledger; only a call that failed with no answer is not in it, so a
restart can undercount by those. 0 turns the lines off and takes the kept ones away. Every call's tokens go to the spend ledger under the role
`summary`, so `pilot spend` shows what the lines cost. This is the one model call a change starts by itself: the fleet summary
asks the watchtower, and every other call waits for a person or a flight.

### Output formats

`--output-format auto|rich|markdown|plain` is taken on any command, and `status`, `cards`, `repos` and `summary` read it. `plain` is the text above.
`markdown` is the Markdown source: the issue and PR as links, each flight's legs in a table, and a leg's screenshot as an
image; for `cards` a heading per card, for `repos` a heading per repo with its worktrees and open PRs as tables. `rich` is that Markdown rendered for the terminal by Console.Lib's `MarkdownOutput`, as `mdcat` renders it: colour,
clickable links, and the screenshot itself on a terminal that can show it. `auto`, the default, is rich only when
standard output is a terminal, `NO_COLOR` is unset and the terminal answers that it shows Sixel. Anything else (a pipe,
a script, an agent's shell) is plain, and the terminal is not asked. Only the CLI renders, through the `RichOutput` it
hands the command tree, so the tree takes no Console.Lib; the GUI and `pilot mcp` write plain for auto
and the source for rich.

Whatever a command prints goes through one writer (`PlainWriter`): a line may hold what another machine wrote, an issue's title or a job's log, and
what a terminal would act on in place of showing it (control characters, colours, the ones that turn the writing direction) is left out. The links on card ids and
what `rich` draws are pilot's own and go past it. The terminal window draws the texts and the fields of its pages in the same way (`TerminalFrame`), each on its row, and tells the
terminal, which opens a link by itself, only of those to a web page or to a page of pilot's.

For the same reason `rich` reads only the pictures that pilot itself put into the text (`RichOutput`'s `files`: a copy the node keeps, what a leg made on this machine, a
design's renders), and a link leads to a web page, to a page of pilot's window (`pilot://`) or to one of those files (`NamedByPilot`). Anything else that the text names stays
words. A path that another node gives is one on its machine, so it is words too, with that node's name. Only a copy which that node keeps is fetched and drawn, and only under a copy's name: an
id of letters and digits, and the extension of an image (`KeptImages`).

What a command writes down for itself (those copies, a design's renders, a break-up or a tidy until it is saved) is in a scratch folder that only this user can write to (`ScratchFolder`):
under the temp folder on Windows, and under `~/.cache/pilot2` elsewhere, where the temp folder is everybody's.

### Say to all

`pilot say-all <text…>` says the text to every session its filters pick, one `say` each (resumed when idle, except a live idle watchtower, which is relayed to; relayed when
mid-turn), and prints a line per session: `ok session/7734b775 (relayed)  <name>  <role>  <state>`, or `refused
session/<id> …` and why. It exits 1 if any say failed, else 0; no session picked says so. By default it picks the
active sessions, working or waiting; `--all` adds idle ones; ended, failed and archived sessions are never picked.
`--role` (once per role: `worker`, `planner`, `reviewer`, `fixer`, `pilot`, `adHoc`, `watchtower`, `validator`), `--flight` (a
code, once per flight) and `--repo` (a repo's folder name, or a checkout's path, which takes the sessions in or under it)
combine, each narrowing the others; within one, any value matches. Two kinds are kept safe: a validator (a session named
`…-validator`: it checks a commit as it stands) is picked only when `--role validator` names it, and the watchtower only
when `--role watchtower` does. The session running the command is skipped. `--dry-run` lists who would be told and sends
nothing. Only the node `--node` names is used, else this machine's. The picking is `SayAllFilter.Pick` in
`Pilot.Commands`, and `pilot mcp` offers the command as the `say-all` tool.

### Jobs

From a session, `pilot run --node <X> --cwd <full path on X> -- <command>` runs the job on another node. The session's own node hands it to X, which runs it as a node-owned job (so X never tries to tell a session it does not hold), and keeps a mirror row for it: X's name and the job's id there, owned by the session, with its flight and leg. The mirror is counted as something the owner waits on, so the leg is not nudged while the job is queued or running; the node follows the job on X, keeps the row's state, and wakes the session once when it ends there, with how it ended and its last lines. The node follows the job over one stream: a drop resumes after the last change applied and takes X's whole copy only when X no longer holds the changes since, and a ping unanswered for 15 s ends the stream. A peer silent past the job's timeout ends the row failed and tells the session. The Background tasks page and the flight's details say `on X as <id>`, and `pilot job <id>` names `pilot job <id on X> log --node X` to read it; a page merging nodes shows the job once, as X's row saying whose it is, and the mirror stands in only while X is not shown or cannot be reached.

On Windows a line headed `bash` or `sh` (a job's, a check's, a kept job's `--restart-if`) is written as it is to a `.sh` beside the job's script and run by Git Bash from that file, so bash's own quoting (`'\''`) holds and no command-line length applies (MSYS cut arguments at 8,186 characters and still exited 0, #2064). A multi-word one, such as `pilot run -- bash -c "echo it's"`, is quoted for sh, not pwsh, by `ShellLine.JoinForJob`, so the job's row, the script review and a forwarded run's scope hold the one text the `.sh` holds. Everything on such a line is bash text, a tail after `;`, `&&` or `|` included: a pwsh tail (`| Tee-Object log`, `if ($?) {...}`) is not run by pwsh and fails in bash. The script review refuses a PowerShell cmdlet or a pwsh-only variable there before the job starts (#2074, "Script review").

A full test suite, a build or a training run is a job, not a worker's turn: a worker types `pilot test <TestClass>...` or `pilot build [<project>]` for the first two and `pilot run -- <command>` for any other long command (the worker brief names these verbs before its job and git rules, and `pilot git` for git), and the node hands it to
the node, which runs it in the folder it was handed from, and the worker ends its turn instead of sitting in a poll
loop. When it ends (by itself, on its timeout, 2 h by default and 8 h at most, or cancelled) the node wakes the session
that handed it over with how it ended, its last lines and the path of its whole log. A session stopped on a usage or spend limit is not retold or rung for until its reset, also right after a node restart (it is read from the session's stored row), and the retell waits `RetellAfter` from the reset; a retell spent into the limit is void and goes once after it. Three rules hold the retell to a turn that can act on it: a told job that a later job of the same owner, command and cwd supersedes is settled with no retell or card; the limit is judged from the stored rows at every tick, so a node restart opens no gap; and the retell clock restarts at the later of the limit's reset and the end of the last outage window. Jobs from every flight share the
machine: `pilot-node --max-jobs <n>` run at once (1 by default). The head of the queue with nothing running starts
whatever the free memory (so the queue never deadlocks on it); a second or later job starts only when the machine has
free what its kind of command needs: the node samples a job's process tree (on Windows every member of its job object too) every 2 s, a run's value is the median of
its samples (its peak is only shown), and the estimate is the median of the last 5 runs of the same key (repo, tool
and verb, project or solution, and `--no-build`, `-c` and whether a `--filter` is given), falling back to the same
target with other flags, the same verb in the repo, then 1 GB. A run whose median is above the estimate raises it at
once; a short spike never does. At the same looks the node reads the tree's CPU time, and a finished job's row records the cores it used (`CoresAverage`: all its CPU over all the time seen; `CoresPeak`: the highest between two looks), not counting time paused and, for a job taken over after a restart, from the first look; a job too short for two readings records none. A kind of job's estimate carries `Cores` (the highest average of the same runs, not the median, as a run that shared the CPU reads low) and `CoresPeak`; under auto (below) they decide whether a job starts, and book a running one until it has been measured itself. `--job-memory <GB>` (0 by default) is a floor: a second job waits for its kind's measured need, or this when that is less. `heavy-memory` (a live setting, `pilot node set heavy-memory <GB>`, 4 by default, 0 turns it off) is the other memory rule: while the machine's free memory is below it, one heavy job (a test run or a solution build) runs on the whole machine, whatever its repo; above it, or when memory cannot be read, only one per repo runs (#1396). The rest wait in
the order they came, each saying what it needs (median and peak) and the memory free now. A run its owner queues again (same command, same folder) while the first still waits replaces it: the older ends cancelled, naming the newer, and wakes nobody, so a burst of fixes runs once (never a running job, a check or a bench). A job's log is kept in the node's data folder
(`jobs/<id>.log`), and its end is served for the GUI (`GET /api/v1/jobs/<id>/log`, a grant's on the LAN).

**Auto jobs (PIL986).** `max-jobs auto` and `jobs-per-repo auto` (`pilot settings set max-jobs auto`, live like the numbers, saved in the settings file) let the free machine decide how many jobs and heavy jobs run, instead of a number. The queue's head still starts at once; each later job starts when its kind of command fits what is free after the jobs running now take what they have yet to claim. A running job is booked at the higher of its kind's cores and its average so far (with no history its average, as is a kept job), until 18 slices of at least 10 s with room are held, 3 minutes of time seen running; from then it is booked at the highest of the last 18 of them, below its history or above it (PIL2114). A slice has room when every look in it read the machine's CPU at 80 percent or less (the reading is an average over 5 to 15 s, so 80 already hides full moments). A slice without room counts only when it is higher than the figure held, so a full CPU can raise a booking and never lowers it: what a job used then says what it could get, not what it wants. The memory claim does not change with this. Whether a job fits is judged by memory and cores, both from the kind's past runs (`JobFit`): the memory estimate (the median of the last 5 runs) against the machine's free memory less a margin of 1.5 GB (what a session start waits for), and the kind's cores (the highest average of those runs) against the machine's cores less a margin of 2 and the cores that work outside pilot uses. Outside load is the machine's CPU less pilot's own: a job is counted by its group's CPU time (the Windows job object), which includes processes that ended between two samples or lost their parent, and where there is no group reading (Linux) by walking its process tree. The last seconds of a job that has just ended, and a session's orphaned processes, still read as outside load. On Windows, outside load at a lower priority class than the job runs at gives way to it and is not counted (pilot #2156): with `job-priority normal` neither Idle nor BelowNormal load counts, with `below-normal` only Idle load is left out, and with `idle` all of it counts; a GUI job runs at normal and is judged so. Linux and macOS count all of it, and a benchmark still waits on all of it. A kind counts as having history when its own key (not a fallback to another target or verb) has runs with cores; a kind with none is judged on memory alone, at `job-memory` as its floor, or 8 GB when that is 0 (a wider estimate when that is more). With no machine sample yet, or free memory that cannot be read, every job is judged as one with no history. The ceilings: bare `auto` runs up to 8 jobs at once and up to 3 of one repo; `auto:<n>` sets another ceiling (`max-jobs` 1 to 64, `jobs-per-repo` 1 to 16 for an auto ceiling; a number stays 1 to 64 and 0 to 16). A number turns auto off again. What still holds a job under auto: `heavy-memory` (below it one heavy job runs on the whole machine), a repo's second heavy job unless `jobs-per-repo` is auto too (with it a second heavy job of one repo runs beside the first when both kinds have history and fit, and either they are in different checkouts, two planes of the repo, or both only consume a build, every dotnet test in them `--no-build`; two jobs of one checkout of which one builds never run together, as two builds write the same `obj` and `bin` and a build overwrites the DLLs a running test host holds, and the step says so), a sibling hold, a kept job and the GUI lane. The queue's slot line names the ceiling and no idle slots, as the slots are not fixed: `2 running, auto, at most 8` (the queued job rows carry `SlotsAuto`, a new nullable member), each waiting row saying what it needs and what is free now; a fixed number reads as before (`2 running of 4 slots`). In the settings file a number stays a JSON number and auto is a string (`"auto"`, `"auto:4"`), so a node from before this reads auto as not set and runs with the default 1. **A check chooses its side (PIL987).** Under `max-jobs auto` a leg's check, once per finish, runs on CI instead of here when the check would run long here (its slowest past pass of the same command took 10 minutes or more; no history is not long) or would wait here (`JobRunner.WouldWaitHere`: a hold, the slots, free memory or cores), CI covers it, and the keeper gives a reservation (`CheckSide`, one pure function that returns the side and its words, such as `on CI: CI has 9 of 16 free` or `here: CI full (16 of 16 in use), run here`). CI covers a check when every step is a `dotnet build` or `dotnet test` of a project the repo's workflow also builds or tests in a configuration it builds (`CiCovers`, read through `CiShape`), and a run can be started: the flight's PR is open and the workflow runs on `pull_request`, or it takes `workflow_dispatch`. `CiChecks` pushes the head early (never forced), uses the covering workflow's run for that head or dispatches the workflow on the branch when no PR is open, and reads the run every 30 seconds on a timer; a green run is the check's pass, a red one fails it with the failed log as the tail, so a failure the flight does not touch is passed over as for a local one. The run is a check job row marked `Ci` (page, state, jobs done of total): it takes no slot, memory or core here, is in no estimate or limit history, has no process, and `pilot job cancel` cancels the run; a newer finish of the leg cancels the run of its older head, and a restarted node finds the run by its head and starts no second. **What falls back to a local run, said in its tail:** CI full or unreadable, a cancelled run, none started in 10 minutes, none ended in 60, a refused push or dispatch. **Never sent:** a fixed `max-jobs`, a flight on the owner's hold or stopped by the loop guard, a private repo, a check planned to differ from CI, a check with a step CI does not run. `dotnet.yml` takes `workflow_dispatch` (the beta jobs stay on a push to main, so a dispatch publishes nothing) and a dispatched run's concurrency group is its branch. The first real dispatch works only once the trigger is on main. The `Ci` member of a job row bumps `StoreContract` to 18: an older node would drop it and read the row as a running local check, count it in its slots and end it as lost at recovery while the run goes on. A CI row whose finish is cancelled while the node runs ends cancelled and its run is cancelled (a stopping node leaves both for the next, which takes the run up by its head), and each look of `PrChecks` ends a CI row no finish waits on any more (`CiChecks.EndOrphansAsync`: its flight landed or was withdrawn, its leg is no longer flying, or its finish ended) and cancels its run. A reservation counts the jobs a run starts (`CiCovers.JobsOf`): each top-level job once per `strategy.matrix` entry (the product of the axes less `exclude`, plus `include`), so `dotnet.yml` reserves 9, not its 4 job keys.

**CI capacity (PIL987).** Under `max-jobs auto` the node knows how much of GitHub's CI has room, counted in jobs. GitHub runs 20 jobs at once for an owner on the free plan, shared by every PR, every push to main and the merge queue, whichever node started them (`CiCapacity.GitHubJobs`). The node counts the queued, waiting and in-progress jobs of every live run of the owner's repos pushed to in the last day, and sorts the runs: `merge_group` runs and pushes to a repo's default branch are the queue's and main's, a run on a `flight/<code>` branch is a flight's, any other counts only in the total. A job on a self-hosted runner counts in none. A live run counts as the jobs it still has to finish: GitHub lists no job before the jobs it needs are done, so when a past completed run of the same workflow and event is known, that run's not-skipped jobs less those done stand for it, if more. What is free for flights is the smaller of the share less the flights' jobs and 20 less all jobs, less what is reserved (5 queue jobs beside 12 flight jobs under a share of 16 leave 3, never the queue's room). The share is `ci-flight-jobs` (1 to 20, 16 unless set, live, shown only while `max-jobs` is auto); the words are `CI has 9 of 16 free` and `CI full (16 of 16 in use)`, and a run needing more than the share is let through only with no other flight job live. The count is read only when asked, at most once in 30 seconds per owner, one read shared by callers that ask together; a read GitHub refused, or one older than 2 minutes, answers `the CI count could not be read`, never a guess. A read costs REST calls only: the owner's repo list (1 call, kept 10 minutes), the newest runs of each recently pushed repo (1 call each), the jobs of each live run (1 call each) and, once per workflow and event for the node's life, the jobs of one past run. Reservations (repo, branch, head, jobs, time) are held in memory by one keeper, the node with the lowest name that answers among this one and the machines of its fleet (the next one when it is away; this node when it has no peer): judged and made in one step under one writer, so two nodes asking at once for 10 jobs each with 16 free get one yes and one no. A reservation goes once its run shows in the count, or after 5 minutes. A machine of the fleet asks the keeper with `ci-reserve`, which is refused to any other; a peer that does not know the verb is no keeper, and a node that cannot ask the keeper gets a no that says so. `pilot status` shows the last count with its age on a node with `max-jobs` auto (it makes no read of its own). A flight's pushes ask it (next paragraph).

**Pushes keep to the CI share (PIL987).** Under `max-jobs auto` every flight push (`PushAsync`, the one path) that starts a CI run takes a reservation first: the jobs of the plane's workflows that trigger on it (`CiShare.JobsStarted`: a `push` trigger that lets the branch through, and a `pull_request` one when the PR is open or about to open, which every push but an early one of a failed finish assumes). A push whose head is on origin already, one that starts no run, and a check's push whose caller holds the reservation (`reserved`) ask for nothing; a fixed `max-jobs` never waits. With no room (`CI full (16 of 16 in use)`, the count unreadable, or another flight ahead) the push throws `WaitsForCiException`, a passing refusal of its own way (`RefusalWays.WaitsForCi`): nothing is pushed, and the step is asked again at the next sweep with no miss, no latch, no card and no ring; the flight's line says `waits for CI: <why>` (`FlightRow.CiWaitSince` and `CiWaitWhy`, nullable) and, after an hour, since when. A finish that already recorded its last leg done stays done and its push follows; an early push of a failed finish is skipped with a note and its outcome unchanged. Flights waiting are served in priority order (the Priority field), then the longest waiting; one that has not asked for 5 minutes is not waited behind. The keeper never gives the merge queue's and main's room (the share and the 20 jobs both bound what is free). **The side's words** of a leg's check, from the one function that chose it (`CheckSide`, `CiCheckOutcome.Words`), are kept on the CI check's job row (`JobRow.Side`), the leg's rerun (`LegRecheck.Side`) and the finished leg (`LegRow.CheckSide`, with the run's page in `CheckUrl`), all nullable and none written under a fixed `max-jobs`; `CheckSides` finds them for the job queue's panel and dump line, `pilot jobs`, the flight page's leg block (the CI run a link with the arrow that leaves the app), the terminal UI and `pilot status`. No view words a side itself.

`pilot test` and `pilot build` are the verbs a worker types in a plane so it composes no dotnet line, no filter quoting
and no `cd`: the node reads the repo's own workflow (`.github/workflows`, through `CiShape`) for the `dotnet test` and
`dotnet build` targets, the folder each runs in and the configuration, and queues them as run jobs of the same owner.
They always run as jobs, never inline (a short run is not taken inline: a `dotnet test` is refused in the session's own
shell, and the queue is where builds run); each prints its job ids and the worker ends its turn, as with `pilot run`.
`pilot test <name>...` turns a bare name into `FullyQualifiedName~<name>`; a word holding `=`, `~`, `!=`, `|` or `&` is an
expression taken as written; terms are joined with `|`. One job runs per CI test project that holds a match, each with only
its own terms. A project whose folder runs Microsoft.Testing.Platform (a `global.json` or `dotnet.config` selecting it, as DIR.Lib and
Serial.Lib have) gets `dotnet test --project <p> -c <cfg> --filter-class *.<name>` instead, `<p>` read from CI's `--project`; there a
bare name is a class name and an expression is refused, naming `pilot run -- dotnet test --project <p> --filter-method <Method>`.
A name matching no test is refused, naming the projects looked in. No name is refused unless
`--whole-suite "<why>"` is given (a worker's own whole suite is run only where its leg was planned with `whole-suite=<why>`, whether its check is filtered or not, or already has a step naming `--whole-suite`); `--fail-fast` passes through. `pilot build` builds CI's build target; `pilot build
<project>` builds that one project and is refused when it resolves outside the plane. A folder in no plane, and a repo whose
CI names no dotnet test or build, are refused with the way: `pilot run -- <command>`.

`pilot git <step>` (#265) is git as one plain command, run by the node through its own git in the flight's worktree, whatever folder of the plane
it is called from (the folder only names the flight, as for `pilot test`). A folder in no plane is refused and runs no git, and so is a plane that
is not on the flight's branch (a detached HEAD included), saying what it is on. The steps: `status` (the short form under a `## <branch>` line),
`diff [--stat] [<path>...]` (the plane against HEAD), `log [<n>]` (one line a commit; with no number the plane's commits past `origin/<base>`),
`commit "<message>" [<path>...]` (stages the named paths, each refused when it resolves outside the plane, or every change when none is named; nothing to
commit is said, not an error; the reply names the new commit's short sha and subject), `fetch` (`git fetch origin`), `merge` (fetch, then
`git merge --no-edit origin/<base>`, then `git submodule update --init --recursive` where the plane has a `.gitmodules`; a conflict leaves the merge in place
and names the conflicted paths, to resolve and finish with `pilot git commit`), and `sync` (fetch, then a fast-forward to `origin/<flight branch>` only, for a
flight that was moved or re-pushed; refused, naming what would be lost, when the plane holds uncommitted changes or commits origin lacks). There is no hard
reset. `push` is refused (the node pushes the branch when the leg finishes), `rebase` is refused (a branch takes its base by a merge: `pilot git merge`), and
any other step is refused with the list. The text a step prints is capped at about 60 KB with a line naming what was cut and how to narrow it, and is in the
reply only: the node's journal keeps none of it.

Sessions are admitted the same way. Reviews and PR fixers wait in a queue: at most `review-limit` of them run on a node at once
(2 by default, 0 for no limit, whatever their model), since each builds and tests in its own worktree, and a start past it waits
for a slot, saying which ones run. And no session starts while the machine's available memory is under 1.5 GB: a claude session and its
build take 0.5 to 1 GB, so a starved machine takes on no other one until memory comes back (#912). The check reads the machine's available
memory at the moment the start is asked (Windows' available physical memory, Linux's MemAvailable), the same reading the machine line's
used figure is the total less; it holds nothing back for sessions still starting. A queued line (`waiting for memory: 1.0 GB available, 1.5 GB
needed to start a session`) says when the node last asked, `(as of 08:43)`, refreshed on every ask (a row is written when the words change or
every 5 minutes), and `(as of 05:46, not asked since)` once the node has stopped asking, so it and the machine line agree or the difference is their age (PIL1749).

A job runs **detached** from the node, and starts, ends and is measured through Node.Lib's `DetachedProcess` (SharpAstro/.github#19). Pilot passes it the job's priority (held on the whole tree it starts), a group named `pilot-job-<id>-<hash of the log path>` and the log file as the output; Node.Lib breaks the job away from the node's own job object on Windows, and on Linux runs it under `setsid` in a systemd user scope when one works, else in setsid's own session. The shell writes stdout and stderr straight to the log and its exit code to `jobs/<id>.log.exit` when it ends. The Running row carries `Pid`, `ProcessStartedAt`, `ExitPath` and `Held`, the lines Node.Lib reported held at the start (`priority: applied (the whole tree)`, `group: applied`, and so on), which `pilot job <id>` prints as `held:` lines. The node's log names each hold that did not apply as `jobs: <id>: <outcome>`, once per hold and reason in the node's life. The node
follows the log file for the tail and step, takes the end from the process exit plus the exit file (no file: failed, no
exit recorded), and stopping the node leaves running jobs alone. Cancel and timeout end the job by its group name (`DetachedProcess.TryEndGroup`, which a restarted node can do too), then by pid, process tree included. `NodeTraffic` reads a git or gh child's I/O with Node.Lib's `ProcessIoAccounting`.

**One job-idle card per idle stretch (#2093).** A running job that has used next to no CPU for the idle window while others queue raises one For-you card, closed when the job ends or the queue empties. A card the node closed because nothing waited (`nothing waits behind it now`) is not raised again for the same stretch, however often a job queues and leaves (the idle marks are in memory, so a node restart raises it again after a full window), and the repeat detector does not count it as an occurrence. A new stretch (CPU used, progress moved, a pause) has a card of its own, and a job that sat idle with nothing queued raises its first card once a job queues.

What a running job's CPU is read from (#2093), for the job-idle card and the watch's cores reading alike. **On Windows** it is the job object's accounting, read with Node.Lib's `DetachedProcess.ReadGroup` by the group's name: user and kernel time of every member, ended processes included. A walk over parent ids cannot do this for a Git Bash job, whose subshells (MSYS `fork` and `exec`) have parents the walk does not reach, so a job that was building and testing was called idle. The walk is what is left where there is no group reading, and a watch or the idle check that has had one never falls back to the walk's lower total (it reads nothing instead). **On Linux** the CPU is still that walk over parent ids (`ProcessTreeCpu`). Only a wait whose CPU stays under the bar (5 s in the 15 min window) is caught: the job object counts every ended process, so on Windows a script that polls by starting a program can pass it and raise no card.

What each OS does with a node's children when the node ends (PIL1494; Node.Lib's `ContainedProcess` replaced the node's own kill-on-close job, and what holds is what its `ContainmentReport` says; a check's report is logged as `containment:` lines for each limit not applied, a maintenance step's and a stream session's is not):

- **Windows:** a check (started directly or adopted by `JobRunner`), a maintenance step and a stream session sit in a job object that kills its members when the node's handle closes, a crash included. A graceful stop calls `Release` on a check's hold, so a running check outlives it and the next node adopts it.
- **Linux:** a check started directly (`ShellCheckRunner`), a maintenance step and a stream session die with the node through `PR_SET_PDEATHSIG`, for the direct child only (its own children are not covered). `Release` cannot clear that there, so a graceful stop does not let such a check finish. A check job the node adopts after launch (`JobRunner`) is held on Windows as before, and on macOS now: on Linux it runs detached in its own systemd scope and outlives the node, and is not contained (no `PR_SET_PDEATHSIG` on a running process, and no extra idle I/O class). A below-normal check or maintenance step on Linux also gets `ionice -c3` from `Background`, a change from the nice-only hold before. An idle check or maintenance step gets Node.Lib's `Idle` (PIL1799): on Windows the idle class through the job's priority-class limit, set before the child runs; on Linux nice 19 and `ionice -c3`; on macOS `taskpolicy -b`. A check's `Idle` that did not hold is logged as a `containment:` line like any other limit.
- **macOS:** there is no `PR_SET_PDEATHSIG`. Node.Lib kills the child itself when the node exits in order; a crash of the node leaves it running. A check the node adopts (`JobRunner`) is held there too, unlike Linux.


While a job runs, its log (the GET above, which the Background tasks page polls) also carries the wrapper's `pid` and
the process `tree` under it (name, pid, depth), read from the OS every 2 s; the node remembers the descendants it has
seen, so a child that outlived its wrapper is still found. When the wrapper is gone, the row still reads running and a
descendant lives, the log says so in `stuck` (`process exited, output still held by <pid>`). `pilot job <id> cancel`
stops a job the usual way; `--force` (`cancel-job` with the arg `force`) kills the wrapper and every known descendant at
once, with no grace, ends the job Cancelled with `cancelled (forced) by <who>` and tells its owner once.

Every job (sh and pwsh, the detached wrapper too) and every `claude` process the node starts, which is what a worker
session's own builds inherit, gets one build environment (`BuildEnvironment`): `MSBUILDDISABLENODEREUSE=1`,
`DOTNET_CLI_USE_MSBUILD_SERVER=0` and `UseSharedCompilation=false`, so a build leaves no reused node or compiler server
behind to hold the job's output, and `DOTNET_PROCESSOR_COUNT=4`, which caps what in the build sizes itself by the .NET
runtime's processor count, a test host's default parallelism among it. It does not cap MSBuild's node count on Windows
(MSBuild asks the OS for the core count; a Release build of Pilot.slnx peaked at 11 worker nodes on 12 cores with it, with
`MSBUILDNODECOUNT`, `MSBUILDCORELIMIT` and `MSBUILDNODELIMITOFFSET`, and with none): no environment variable does, only
`-maxcpucount:4` or a `Directory.Build.rsp`, which edit the build.

`pause-job job/<id>` freezes a running job's whole process tree (every process the node reads under it, on Windows the members of its job object too, which a walk by parent id misses under git-bash (#2093), and on Linux the job's process group; `pilot job <id> pause`, the `job_pause` MCP tool, **Pause** in the GUI) and `resume-job` thaws it (`pilot job <id> resume`, `job_resume`). A paused job stays Running, so it keeps its slot. Its row records `PausedAt` and `PausedFor` and is the truth: a restarted node finds a paused job still frozen and reading paused, and resume, cancel and the timeout reach it by pid as for any job. Its timeout does not count the time it is paused, and cancel or a timeout thaw the tree before they kill it, so nothing is left frozen behind.

A pause keeps who paused and, with `pause --why`, why it waits and what would let it go on (`PausedBy`, `PausedWhy` on the row, one line); the `ok` line repeats the reason, so a node that dropped it shows. `pilot jobs` says `paused since Thu 17 Dec 09:03 by <who>: <why>` (the date only on another day, `LocalMoment`; the reason cut there and whole in `pilot job <id>`), and the Background tasks page and the flight page say the same beside `paused`. Resume, cancel and the job's end clear them. A job paused for 12 hours or more raises one For-you `job-paused` card, once per pause, offering Resume and Cancel; it closes when the job is resumed or ends.

A worker that finishes its own leg is stopped after 90 s, once it has said its report. Claude Code tears down a worktree
its `-w` session entered when that job ends by itself, keeping the branch; the node checks a plane out again from its
branch before any worker goes in, and lands one that is already gone.

**A job progress (#262).** A running job carries one reading (`JobRow.Progress`, nullable), so a long build, test run, stacking or training run says how far it is. The grammar, at the start of a line of the job's output after optional whitespace: `pilot: progress <done>[/<total>][ <unit>][: <state>]`, `pilot: progress <percent>%[: <state>]` and `pilot: state <words>` (a state alone keeps the last numbers); numbers are invariant-culture integers or decimals, the unit is one word, and a malformed line is no report and stays a plain line. The readers sit behind `IJobProgressReader`, held in `JobProgressReaders` in the order they win: the job's own report lines, the test results (#263), then a dotnet build's projects; the first with a reading is the job's, and a new reader is one entry in that set. The reading shows through one wording (`JobRow.ProgressSoFar()`) in `pilot jobs`, `pilot job <id>` (with the reader and when it last moved), the Background tasks page, the flight page and the flight's waits line (`leg build flying, job j12 running: 412/512 frames`, also on a rechecking leg). It changes two rules. The job-idle card does not rise, and an open one closes (`the job reported progress`), while the reading moved inside the window, whatever the CPU, as a GPU run reads near idle; a reading that only repeats moves nothing, and the card that does rise names the last reading and how long ago it moved, or says the job reported none. The job-long ring card states the reading and, with a total and done above zero, the time left at the rate so far (`JobRow.TimeLeft`: running time less paused time, times what remains over done), also shown by `pilot job <id>`. A build's projects are counted from MSBuild's `<project> -> <path>.dll` (or `.exe`) lines, and its expected total comes from the last ended run of the same command that read the build, so a job that only builds learns one while the build phase of a combined `dotnet build && dotnet test` job has none (its test reading wins once tests run). A cloud bench (`JobRunner.Cloud.cs`) reads no progress: it is meant to show only its own step, the VM's last line. The worker brief teaches the report line.

#### Kept jobs

`pilot run --keep -- <command>` starts a kept job: a registered job of the node (its row carries `Kept`, a `KeptJob`
record, not a new job kind) for work that has to hold all night, a long training or a soak. It may run up to 72 h (24 h
by default, `--timeout` sets it; every other job stays capped at 8 h), takes none of the load rules' places (no max-jobs
slot, no jobs-per-repo share, no heavy place) and starts whatever the free memory, and a running kept job counts as
nothing running for the memory rule. A bench still waits for a running kept job (its step names the job and how long it may run), but
holds nothing behind it meanwhile: the jobs behind it start, since a kept job may run for hours. A paused job (running, but
frozen) does not hold a bench; a sibling or build hold still applies. It outlives the session that queued it: a session's end, a landed flight and `DropQueuedOf` leave it
alone, and only `pilot job <id> cancel` (or its timeout) ends it. It is never rung for as idle, a long job, a runaway or
a slot hog, and a busy process under its wrapper raises no card. `--keep` is refused with `--alone` or `--gui`, from a
Worker, Reviewer, Planner or Fixer session (a kept job outlives its flight), and by a node below wire 38. `pilot jobs`
shows `running kept` and `pilot job <id>` adds `kept: may run <timeout>, takes no job slot, outlives its owner`. A
restarted node recovers it still kept, with its own timeout and every exemption.

A kept job may be restarted and stopped. `--restart-if "<command>"` makes its wrapper run the line again after each exit
while that command (run in the job's folder, built as the line is, so a `bash` or `sh` head runs Git Bash) exits 0, at
most `--restarts <n>` times (3 by default, 20 at most; refused without `--restart-if`); `--stop-file <path>`, relative
to the job's folder, names a file the line reads at its safe points (refused when it exists when the run is asked, as the
job would stop at once). Each is refused without `--keep`. The loop is in the wrapper, the group's direct child for the
whole job, so one Windows job object or systemd scope covers every run and the restarts go on while the node is down.
After each run it ends when a stop was asked (the node's marker `<log>.stop` or the stop file exists), when the cap is
reached or when the condition exits non-zero; otherwise it writes `pilot: kept job restart <k> of <n> after exit <code>`
to the log, sleeps 30 s (`JobRunner.KeptPause`) and runs the line again. The exit file holds the last run's code, written
once at the end. The node reads the restart lines like test results: `Kept.Restarts` and the step say `restart 1 of 3`,
`pilot jobs` and `pilot job <id>` show it, and a node that recovers the row reads the count from the log again.
Two stops: `pilot job <id> stop` (verb `stop-job`, MCP tool `job_stop`, wire 38) is the soft one. It writes the marker
and, when the job has one, the stop file (`stop asked by <who> at <time>`), records `StopAskedBy` and `StopAskedAt`, and
the job ends at its next safe point and is not restarted; without a stop file the current run goes on to its end and no
restart follows. The end tell says the job stopped at its safe point and who asked. It is refused for a job that is not
kept or not running, naming `pilot job <id> cancel`. When the job has ended the node deletes the marker, and the stop
file only while it still holds the text the node wrote. `pilot job <id> cancel` is the hard stop: the existing group
then tree kill, with no restart after it.

A kept job wakes whoever follows it, past the session that queued it. The owner is the follower. `pilot job <id> follow`
(verb `follow-job`, MCP tool `job_follow`, wire 38) run from a session makes that session the owner, so the end, the
restarts and the wakes go to it and no longer to the old one, and says how the job stands; on a kept job that ended and
was not told to a live session it says how it ended and marks it told, and closes the card below. It is refused from a
terminal (no session to wake), for a job that is not kept, and for a flight's or PR's session. Each restart the node
reads from the log is told to the owner once (`Your kept job j12 restarted (1 of 3) after exit 1`); `Kept.RestartTold`
is on the row, so a recovered runner does not tell it again. `--wake-when <regex>` with `--wake-file <path>` (relative to
the job's folder; the job's own log when left out) makes the node read that file's last non-empty line every 15 s while
the job runs and tell the owner once for each new line that matches (`Your kept job j12: status.txt's last line is now
"done: r21h_s0" (it matches done:|FAILED)`); `Kept.WokeLine` and `WokeAt` keep it across a node restart. An invalid pattern is
refused when the run is asked, and a match times out after a second. A restart or a wake with no live owner is only kept
on the row, which `pilot job <id>` shows with the follower, the wake file and pattern and the last wake. A kept job that
ends while its owner has ended, or with none, raises one For-you card, `job-kept-ended`, naming how it ended, its restarts
and the commands `pilot job <id> follow` and `pilot job <id> log`. The overnight training chain:

```
pilot run --keep --timeout 36h --restart-if ... --stop-file ... --wake-file status.txt --wake-when "^(done:|FAILED)" -- pwsh -File chain.ps1
```

### Benchmarks

A benchmark is only worth its numbers when nothing else runs beside it. `pilot run --alone -- <command>` queues one
exclusive job (kind `bench`): it goes ahead of the other queued jobs, waits until no other job runs and the machine's
CPU is near idle (15 % or less, `JobRunner.BenchQuietCpu`), and then **holds the other jobs**: no other job or check
starts while it runs (their steps say `a benchmark (<id>) holds the node`), and the queue picks up again when it ends.
A benchmark, queued or running, never holds a leg start: new leg workers, planners, reviewers and PR fixers start as
admission allows. One bench job runs at a time.
A queued bench holds the other jobs only while ordinary running jobs are in its way, which end on their own. It
yields instead (its step says `other jobs run meanwhile`, and the jobs behind it start) when holding the queue would
drain nothing for a long time:

- a kept job is among what it waits for;
- the CPU outside pilot has been over 15 % in **every sample for 1 minute** (`JobRunner.BenchYieldAfter`);
- no ordinary job runs and the whole CPU has been over 15 % in every sample for that time.

Once the bench has waited longer than 30 minutes (`BenchQuietWait`), the two loads must have lasted **5 minutes**
(`BenchYieldAfterLongWait`): every job let in ahead of an old bench can push it back again. A sample at or under 15 %, or
no reading, begins the time again, and one short burst starts nothing (PIL2136). Load that lasts still lets the jobs run
(#759). Every sample counts, one the node does not publish for moving too little included. The CPU of a running job, a
kept one too, is not counted as load that lasts: the time for the last rule starts with the first sample taken after the
last job ended, however short that job was. More than 45 s without a sample (`SustainedLoad.LongestGap`: the machine
slept, the sampler stopped) begins the time again as well, and a sample from before the node started never counts.

The CPU outside pilot is read for this rule without the share of `MsMpEng`, `MpDefenderCoreService`, `NisSrv` (Windows
Defender), `SearchIndexer` (Windows Search), `VBCSCompiler` (the .NET compiler server) and Windows' `System` process
(pid 4: kernel work such as file system filters, process starts and cache writes). They work because a job runs, so
their load is no reason to start another one. With no ordinary job running the whole CPU counts, theirs included.
What the machine row and `pilot status` show is unchanged, and the bench itself still starts only when both figures are
at 15 % or less.

Kernel load of the person's own programs counts in `System` too, so beside a running job it starts nothing. The running
jobs end on their own, then the whole CPU counts, and the jobs behind the bench start one at a time, each after the load
has lasted 1 minute (5 once the bench has waited 30 minutes) and the one before it has ended, until the load ends and
the bench starts. So the queue moves slowly and is never held for good.

A paused job counts for none of this. While a bench runs, `resume-job` of any other job is refused
(`benchmark <id> runs alone: resume job <id> once it ends`), since nothing may thaw beside its measurement.
A bench still queued after 30 minutes rings its owner (`job-bench-busy`) with what it waits on: outside load, the
busiest processes, and kept jobs by id with how long each may run. While an ordinary job runs, load of the processes
named above (`System` included) raises no card, since the bench then waits for that job. Once the last job ends, the
CPU is read for the card only from the second sample taken after that, since the first still spans that job. The card and the message to
the owner's session also say how many jobs started ahead of the bench, kept jobs included, and name the last three. A
job that starts ahead of two queued benches counts for both. The count is not stored: after a node restart it begins
again and says so (`since the node started`). Both are sent again 30 minutes
after the last telling if at least one more job has started ahead since; with none, the owner is not told again. An open
card gets the new words and rings again; a card the person dismissed is not raised again for that bench, while its session
is still told. Cancelling the bench is the owner's choice.

`pilot bench <repo> (--ref <ref> | --baseline <ref> --candidate <ref>) [--fetch <cmd>] [--pr <n>] [--timeout 2h] -- <command...>`
is that job made for a repo. The node updates the repo from origin, checks each ref out in a short-path **detached
worktree** inside the repo's `.claude/worktrees` (named `b1`, `b2`, so BenchmarkDotNet's generated folders stay under
Windows' 260 characters, and it finds exactly one project), and queues one job whose script runs, per ref in order
baseline then candidate and inside its worktree, a marker line naming the ref (so the log reads in sections), the repo's
fetch step and then the command. A ref that fails does not skip the next, and the cleanup always runs. When the job ends
however it ends, the node gathers each worktree's `BenchmarkDotNet.Artifacts/results/*-report-github.md`, puts the tables
under a heading per ref with its short commit (plus the job's exit and log path) on a **bench-result** card for you, comments
the same on the PR when `--pr` is given, and removes the worktrees. A ref with no results file says so instead of showing an
empty table. Like `pilot run`, the call wakes the calling session when the job ends; end your turn after it.

The Codecs example (issue #675), an A/B of a branch against main on the external WebP codec:

```
pilot bench Codecs --baseline main --candidate my-branch --pr 123 --fetch ./fetch-webp-external.sh --timeout 3h -- \
  dotnet run -c Release --project benchmarks/SharpAstro.Codecs.Benchmarks -- --filter '*External*'
```

The run is without `--inProcess`: BenchmarkDotNet builds and starts its own process per benchmark, which is what the
detached worktree and its short name are for. A node that stops while the job runs leaves the worktrees and the post
undone; the next bench picks free names beside them.

**Where a bench runs (#823).** A bench on a busy machine waits for a quiet CPU and then carries whatever else the machine was
doing, so the node can be told where a bench may run in Azure instead: a spot VM of a fixed size, image and region, so two
runs compare. These are settings (`pilot settings`, `pilot set node <key> <value>`), live as soon as they are saved:

| key | takes | default |
|---|---|---|
| `bench-cloud` | `on` or `off`: the Cloud benches switch | unset: on exactly when `bench-subscription` and `bench-resource-group` are both saved |
| `bench-subscription` | the Azure subscription id (a GUID) | unset |
| `bench-resource-group` | an Azure resource group name | unset |
| `bench-region` | an Azure region, as `az account list-locations` names it | `westeurope` |
| `bench-vm-size` | an Azure VM size | `Standard_F8s_v2` |
| `bench-image` | a marketplace image URN, `publisher:offer:sku:version` | `Canonical:ubuntu-24_04-lts:server:latest` |
| `bench-spot-price` | the most to pay per VM hour, in USD | `0.30` |
| `bench-monthly-cap` | the most cloud benches may cost in a calendar month, in USD | `50` |
| `bench-auth` | `az-login` (this machine's own `az login`) or `service-principal` | `az-login` |
| `bench-sp-app-id`, `bench-sp-tenant`, `bench-sp-secret` | the service principal's app id (GUID), tenant (GUID or domain) and secret | unset |

**`bench-cloud` off means every bench runs on the node's machine**, whatever Azure values are saved (they are kept for next time,
and `pilot settings` counts them as hidden with a saved value); the answer says `cloud benches are off: bench-cloud is off`. Unset,
the switch is on exactly when a subscription and a resource group are saved, so nobody's benches change. A bench already on a VM when
the switch is turned off still ends and is cleaned up (the end and the sweep of a lost one read the saved values without asking the
switch), and its cost still counts in the month's spend. **An unset subscription or resource group means cloud benches are off**
too, and every bench runs on the node's machine exactly as described above; the answer to a `set` of any of these keys says whether cloud benches are on. With `service-principal` the app
id, tenant and secret must all be set too. Nothing secret is in the repo: `az-login` stores nothing, and the secret lives only in
the node's `settings.json`, which the Settings page, `pilot settings` and the answer to `set` show only as `set` or not.

`--local` (`pilot bench ... --local`, `pilot run --alone --local -- <command>`) keeps one benchmark on the node's own machine, for
one that needs its hardware (a camera, a GPU kernel test): it is never sent to a VM. The job's row keeps it as `Local`. A job row
also has an optional `BenchVm` (size, image, region, price per hour, minutes, cost, evictions, and why the bench ran local when it
did); both fields are optional, so `NodeWire.Version` stays.

**Setting cloud benches up once.** The owner does this on the node's machine, one time:

1. Install the Azure CLI and sign in with `az login` (the default `bench-auth az-login`), or make a service principal and set
   `bench-auth service-principal` with `bench-sp-app-id`, `bench-sp-tenant` and `bench-sp-secret` (the secret is kept only in the
   node's `settings.json`).
2. Make a resource group for the bench VMs (`az group create`), and set `bench-subscription` and `bench-resource-group`. These two
   switch cloud benches on (or set `bench-cloud on` once they are saved, and `bench-cloud off` to stop sending benches to Azure
   without losing them); the node deletes each VM and its resources when the bench ends, so the group stays empty.
3. Leave `bench-region`, `bench-vm-size` and `bench-image` at their defaults unless a bench needs more cores, and set
   `bench-spot-price` (the most to pay per VM hour) and `bench-monthly-cap` (the most the month's cloud benches may cost).
4. A bench that needs the machine's own hardware takes `--local`. Once the month's cost has reached the monthly cap, the next
   bench runs on the node's machine instead and says why (a bench that starts just under the cap can run past it).
   `pilot run --alone` with cloud settings goes to a VM too: its command runs under `bash` on Linux at the checkout's root, from
   a clean checkout only, so a command that needs pwsh or Windows takes `--local`.
5. If the node stops or crashes while a bench runs on its VM, the node that takes the row up (on its next start) deletes the VM and
   its resources by name and by a sweep of the resource group, and ends the row saying what was deleted or could not be.
6. A spot eviction re-queues the bench once on a new VM, and a second eviction ends it.

**Seeing what it cost.** `pilot jobs` and `pilot job` add the VM to a bench's line (size, region, minutes, cost and evictions; or
why it ran local), and nothing to any other job. `pilot spend` ends with a line for this calendar month's bench VMs (runs, minutes,
cost against the cap), and the Spend page shows the same under the token figures. That line is of the month, not of the window
picked, and it is left out while cloud benches are off and none has run. The figures come from the job rows, and are the
`SpendReport.Bench` member, optional so `NodeWire.Version` stays.

### The MCP server

**Sessions the node starts are lean.** Every session it starts or resumes (watchtower, planner, worker, reviewer, validator,
fix) passes `--strict-mcp-config --mcp-config <data folder>/mcp.json`, so it loads pilot's own server (`pilot --node-socket
<socket> mcp`) and nothing else, plus `--autocompact auto`, which pins the auto-compact window to Claude Code's default (it does not switch compaction on; that is the `autoCompactEnabled` setting, on by default). All of these
are start options: the node records them, and a resume with nothing on file (or flags on file that lack the strict config
or the config file, see `RespawnFlagsCover`) passes them again. The file is rewritten only when its contents change. A repo
that wants an extra server for its legs lists it in its `PILOT.md` under a heading `MCP servers for legs`, one bullet per
server name (`- inspector: why`), and defines it in its `.mcp.json`; the node adds just those to that repo's config, written
as `mcp-<repo>.json`. None listed means pilot's server only. The one-shot `claude -p` summary and relay calls keep no MCP.

`pilot mcp` serves the same commands to any MCP client (Claude Code, the desktop app) over stdio, from the same binary.
To add it to Claude Code, for every project:

```bash
claude mcp add --scope user pilot -- pilot mcp                  # pilot on PATH; else its full path
claude mcp add --scope user pilot-desk -- pilot mcp --node desk:7700   # a node on the LAN, after pilot connect
```

Every tool also takes an optional `node` argument (a name such as `DE1`, a host, or `host:port`, as `pilot nodes` lists
them): a call with it runs on that node, a call without it on the server's own node. Resources stay on the server's node.
The exceptions offer no `node` and refuse one: `nodes`, `nodes_add`, `nodes_remove` and `gui_overlaps` are about the
server's own machine and run there even when the server was started with `--node`, and `node_label` and `node_taint`
name their node in their first argument. `connect` keeps its own `node` argument, the node to pair with.
A command that needs a path on the target machine (`--repo` of `flight_create` and the issue tools) says in its schema
that on another node it is required and is that machine's checkout path; the refusal for a missing one names the node and
points to the `repos` tool (`pilot repos --node <node>`) to learn it.

The **tools** are the command tree itself, so a new command is a tool with no change here: every command with an action
is one, named by its path with `_` (`status`, `flight_create`, `flight_review`, `leg_plan`, `leg_go-around`,
`job_cancel`), its arguments and options its input schema (by their long names, `done-when`; a `string[]` argument an
array of words, a flag a boolean, a choice an enum). A call is spelled back into a command line and run by the CLI's
own handler, from the folder the server was started in, so inside a plane the leg tools need no leg named. The result
is what the command printed; a refusal (with the node's reason), a usage error and no node are results with
`isError`, as exit codes 1, 2 and 3 are on the CLI. A call is from the Claude session running the server where the node
knows it (`CLAUDE_CODE_SESSION_ID`, matched against its current id and the ones before the node resumed it), as a CLI
command is, and a session the node does not know yet, run inside a flight's plane, is that plane's own session (its leg's
worker, a validator, the reviewer, else the planner `<machine>-<flight>-plan` of a flight that has no session row yet; the node also reads a
`<machine>-<flight>-plan`, `-review` or `-<leg>` name as that flight's with no row), so the watchtower's own merge or land is still refused and a flight's is never an assistant's;
else from the client by the name it gave in `initialize`; else `mcp`. Every call carries the `Agent` flag (an MCP
client is a Claude session), so it is an assistant's unless a session the node knows for a flight or the lookout says otherwise
(**Who may do what**).

The **resources** are the snapshot's pieces as JSON, each row as the node's wire writes it: `pilot://flights`,
`pilot://legs`, `pilot://cards`, `pilot://sessions`. The designs are resources too: `pilot://designs` (the list) and, per
design, its record, its DESIGN.md (current, a named version, the draft) with each frame linked to its render, each screen's
render as `image/png` (at the design size, or a terminal size with `?size=<cols>x<rows>`) and its chat;
`resources/templates/list` has the URI templates. A client that sent `resources/subscribe` for any URI of a design is
told with `notifications/resources/updated` (that URI) when a version is published, the draft changes or the chat gets an
entry, and every subscriber with `notifications/resources/list_changed` when a design is added or removed;
`resources/unsubscribe` ends it. The node has no design event and the designer writes draft files directly, so the server
itself watches: while anything is subscribed, one loop (every 15 s, the Designs page's own interval) reads each subscribed
design's record and chat and compares the version count, a hash of the draft's `DESIGN.md` and `prototype.json` and the
chat's last entry with what it saw last; a read that fails waits for the next tick. Replies and notices are written under
one lock, so a notice never lands inside a reply line. The server is a hand-written JSON-RPC 2.0 loop (`initialize`,
`ping`, `tools/list`, `tools/call`, `resources/list`, `resources/templates/list`, `resources/read`, `resources/subscribe`,
`resources/unsubscribe`) on source-generated JSON, AOT like the rest.

**Updates.** A server lives as long as its session and a host does not restart a stdio server it lost, so the server the
client started watches the installed version (after each message and on a quiet timer) and, on a newer one, starts the
newest binary's `pilot mcp --handed-over` (a hidden option), replays `initialize` to it, sends `tools/list_changed` once
and relays both ways. It stays at most two processes deep however many updates there are: a hand-over child never looks
at the installed version nor hands over, and the client-started server swaps its child on each later update, but not while the
child owes a reply to a call sent within the last 8 hours: it waits for the last reply, so a call in flight across an update
is answered. Replies owed to older calls are passed on for a bounded wait before the old child is disposed. A server whose parent process is itself a
`pilot mcp` (the parent's image is `pilot`, also moved aside, with an `mcp` argument) counts as a hand-over child too, so
a root from before the flag existed cannot grow a chain; for a chain already running, `/mcp` reconnect in the owning
session replaces it. A swap that fails (the binary cannot start,
or the new child ends or does not answer `initialize`) keeps the current child serving, logs why once, and is not
retried for that version.

## The GUI

A button that asks the node something is made through `Presses` (`Pilot.Ui/Presses.cs`): it reads its working label on the frame it
is pressed, takes no second press, then shows the taking at once or the refusal in the node's words where it was pressed. A test
(`ButtonFeedbackTests`) arranges every page and fails on a node-bound button made without it; the buttons it lists as local-only
(navigation, folds, links) each say why they need none.

A button whose outcome is a new state of its row (Put into or Take out of maintenance, Pair, Forget, Prepare to reboot, Cancel reboot,
Resume sessions on a Fleet row, and the Cancel or Resume button of the reboot band on Home and Flights) is made through
`Presses.WaitingButton`: once the node took the press it keeps its capitalised working words (Putting into maintenance…, Cancelling
reboot…, Resuming sessions…), dimmed with no hit and never the done mark, until the row shows a different state, and the wait is capped by
the taken window (`TakenFor`, 2 minutes) so a lost read leaves no dead button. A refusal is still marked refused, with the node's words.

**What a click opens.** A link opens in the browser when it is a web address: an absolute `https` or `http` one with a host. Any other is not opened, whether it
came from GitHub, a session or another node, and a toast says so (the cat says it in its card). A file or a folder (a log, a plane, a repo, an artifact) opens when a
row of this machine's node names it. One that a row of another node names is dim or disabled, with that machine in its tooltip, and a window on a node of another machine
(`--node`) offers none. One place decides it for the window, the terminal and the cat (`SystemOpen` in `Pilot.Ui`; both hosts take it from `PilotChrome.LinkAway`), and a test
(`SystemOpenTests`) names the files that have the system open anything.

`pilot-gui` flies a flight on its own. The rail has **Sessions** (every Claude session on the machine: model, effort,
context against its window, last response, state, spend, usage in the header; a bar to say something to the selected
one) and **Flights**. On Flights the selected flight shows its legs (steps, go-arounds), its review, its PR and
artifacts (a click opens them), and what can be done with it now: **Start <leg>**, **Open PR**, **Review again** run
at once. **Redo leg** and **Remove** need words, so each opens a one-line field under its button (also in a flight's page and
from the row menu) asking why: Enter sends the verb (`go-around`, `remove-leg`) with that why to the flight's own node, Escape
closes the field. **Plan a leg** needs a goal and a Done-when, which the planner writes: it opens the Chat page with
`plan a leg on <code>: ` in its box for the person to finish, and the watchtower's plan card comes back to confirm; only on this window's own node's flights, since the chat's watchtower runs `pilot` against that node and another node's flight has no such leg there. There is no
command bar: the page says what the last action answered in one line under the flights, and anything else is said in the chat
(or run with the `pilot` binary and its MCP server, `pilot mcp`).

**A flight's page** opens in place of the table: Enter on the selected flight, a double click, **Open flight** in its
panel or right-click menu; Escape or **← Back** goes back to where it was opened from. The wheel scrolls it, and so do Up and Down (a
line), PageUp and PageDown, Home and End, which is how pilot-tui reaches the lower legs. Its header has the flight's state, its PR and
review, and the same actions as the panel. Each leg follows in the flight's order as a block: its state, how many steps
are ticked and its go-arounds, then its **Goal**, **Done when** (and the **Check** the node reruns, when it has one),
every checklist step as `[x]` or `[ ]`, the worker's **Report** (**Why it failed** on a failed leg) and the artifacts
its sessions recorded (`pilot artifact`), each at its latest (a title recorded again replaces the earlier one), newest
first. An artifact's title opens it: a URL in the browser, a path in its viewer, and a path also has **folder**, which
opens the folder it is in. A path opens on the machine it is on: for a flight of another node, and for what came with a flight that moved here
(`Artifact.MadeOn`), the title is dim and its tooltip names that machine. The pictures among them (png, jpg, gif, webp) also show in the flight's PR, in a **Captures** section
the node writes when it opens or updates the PR, each uploaded once (`gh pr edit --attach`, gh 2.99 or newer: `pilot-node setup` says when it is older). 
All of it is the node's own leg rows (`LegRow.Checklist`, `.DoneWhen`, `.Artifacts`), so the
page needs nothing the node does not already send, and pilot-tui shows the same page (the view model is
`FlightDetail` in `Pilot.Ui`). `pilot-gui --capture out.png --page flights --flight <code>` renders one, with its text
in `out.png.rows.txt`.

The **Repos** page (Ctrl+5) is every tracked repo as a row (a repo is tracked as `RepoCatalog.Tracked()` says: flown in, archived flights included, reviewed in, holding an idea, or carrying PILOT.md; or it holds a worktree or an
open PR of a flight; **All repos** in the header adds the rest under the node's roots). A repo row shows its main checkout
(branch, clean or dirty, ahead and behind `origin/<default>`) and its open PRs (number and title, draft or ready, where the
checks stand; a click opens the PR). A repo cloned on several nodes is still one row, by its GitHub owner/name: the row lists its nodes, its open PRs once, its flights summed (the split by node on hover) and its worst clone in words, and each node's clone is a sub-row under it with that clone's branch state, worktrees and flights, **New flight** starting on this node's clone; a repo with one clone looks as it always did. Right, or a click on the triangle, lists its worktrees (or its clones) under it as the Sessions page
lists subagents (Left puts them away). A worktree row shows its branch, its folder (a `PlaneLink`: a click opens it in the file manager and a right-click offers Copy path; a worktree of another node is opened from that node's window, and its tooltip names that node; a window on a node of another machine opens none, and the right-click still offers Copy path), its diff against the default branch (files, `+`
added, `-` removed), its flight (a click opens it on the Flights page), its PR, and three things derived from the feed the
window already has, not from calls of their own: **the session** working in it (its folder, or any live session of its
flight): `working`, `waiting` (on you), `idle` or `none`, with what it last said (what it waits on, its API error, or when it
last responded), the session's name opening its transcript; and **the action**: `card waiting: <title>` when an open card is
about its flight or one of its legs, `leg <name> flying`, or `nothing`. The rows are the node's `RepoStatus`
(`GET /api/v1/repos/status`, cached by the node), merged across the fleet and filtered by the header's node pills like the
other pages; the window asks each node for it every 15 s only while the page is shown and for a minute after, so a closed page
costs nothing. Columns drop as the window narrows. `pilot-gui --snapshot <file> --capture out.png --page repos` renders it
(from the bundled `Fixtures/repos.sample.json`, or from the live node's status without `--snapshot`), the worktrees listed.

The page acts too. **Sync**, at the top, runs `sync-repos` on this window's node: the button reads *Syncing…* while it runs,
then each repo's outcome is listed under the header (updated, current, skipped with why, failed with why) until the next
sync or the ×, and the page's status is read again. Each repo row has **New flight**: it opens the Flights page's new-flight
wizard on that repo, at its issue step. There **New issue** (the footer; Ctrl+Enter creates) takes a title and an optional
text, makes the issue through gh (`create-issue`) and picks it, so the review and Create (which makes the flight and starts
its planner) follow with no command typed; Escape closes the form first.

A GitHub repo of this node that is not set up yet (`RepoStatus.HasPilotMd` false: no PILOT.md in its checkout, nor on origin's
default branch where the checkout is behind) has **Set up** beside its name, in the window and the terminal; it is listed with
All repos on, and a peer's clone, a repo with no GitHub remote and a status from an older node (`HasPilotMd` null) offer none. It
runs `setup-repo` on this node's clone (a joined repo acts on this node's), the button reads *Setting up…* while it runs, and each item's
outcome (made, present, skipped, failed, each with its detail) is listed under the header through the same band as the sync's, with
long details ended in an ellipsis and the whole line on hover, until the next press or the ×; a refusal is said in the node's
words. The button goes once the node has read the repo again and finds the PILOT.md.

The right panel is the watchtower's: its state and context, its Remote Control link, then the cards with their buttons
(Merge is a card's) and what was handled, and at its foot a **Chat with the watchtower** shortcut to the Chat page (the
panel once had a box to tell it things; that box is the chat's now). Every open card also has **Chat about this** (#400),
beside its choices (`CardsView.OnChatAbout`; dead while a press of the card is with the node, absent from a handled or
closed card, from a card of a node that this machine may not command and from one that is shown on its own machine only, as every machine
shows the chat); the flight page's merge block has the same button for its
card. It shows the Chat page with the card quoted above the box (see below) and the keyboard in the box.

**How choices are shown and answered (#953, #955).** Every choice carries its consequence (what runs, what stops, what the person sees next; by verb, args, card kind, and whether its PR is a flight's, as `review pass`, `reboot cancel` or `fix-pr` on a flight's PR do something else than their verb alone) and, where it starts a paid session, its cost (tokens and dollars of the leg's last run, else the role's median, the model in a word, what the flight has used, and the week's state past 90 %). A card asks questions as data (`CardRow.Questions`: each question, its options by tag, the recommended one), and `CardAnswers.Compose` makes one answer for all of them. `ChoiceListRule.IsList` (Pilot.Contracts) says how a card draws its choices, for every client: a card with questions, more than two choices, or two of which a label is over 32 characters or an explanation with its cost over 56 is a **choice list** (`ChoiceList`, one component for the cards panel, the page, the Ideas ask and the chat's single-choice questions): a row per option (label in the bold face shipped beside the UI one, whole explanation, cost), the recommended one first and preselected, own words as the last row opening a box in place, one list per question, and one action, the only thing that sends; a click on a row only picks it. A card with one or two short choices keeps its buttons, each with its consequence and cost under it, a button that asks for words and the own-words row included. A list that can no longer be answered marks only what is known to have been chosen: the choice the answer underway or the outcome names, or the picks sent from this client; never the recommended row, and nothing when it is not known. Picks and typed words are dropped once their card is gone from the panel. The keys and their cursor are the terminal's alone (`CardsView.NumberRows`): in the window a click only picks, and no text moves. In **pilot-tui** each row says the number `pilot answer` takes (a question's option: its tag, `1A`); the plain digits stay the page keys, so a number is a label and never a key. One list at a time has the keys, the one clicked or the next by **Alt+Down**, shown by a cursor row: Up and Down move through the rows of every question and then the action, Enter on a row picks it and moves on, Enter on the action sends, Esc lets the keys go; a text field that has the keyboard keeps it (Enter on own words puts the keyboard in the box, Esc leaves it), and a list that is not drawn holds no keys (`PilotChrome.ShowLists`: the bar when it is open, and the Notifications page with the bar collapsed). Own words are sent through `OnAnswerWords` (`pilot answer <card> <number> <words>`). The small surfaces never send a choice of a list by a stray click: a toast and the desktop cat's bubble show one **Choose an answer** button (`ChoiceListRule.ChooseLabel`) that opens the card; other cards keep their buttons there.

**The card of a pairing only leads to it** (`CardRow.Pairing`). On the panel, the Notifications page, a toast and the desktop cat it shows its title, its
summary, whole, and one button, **Open** (`ChoiceListRule.OpenLabel`), with Dismiss where the other cards have it. It has no field and none of its choices, and
does not say what the pairing lets in: a code is typed, and a pairing refused, in the pairing's own view on the Fleet page (`PairingView`,
[below](#pairing-on-the-fleet-page)), where Open leads, and a click on its desktop toast. Dismiss on the panel and the page is a no while a code is waited for, as the
node takes it; on a toast it only closes the toast.

A choice the node would refuse right now (`ChoiceStatus.Unavailable`, #792: its flight is held, its session is gone) is drawn dead,
the same size as the live button and answering nothing, with the node's reason (`TIA1 is held: waiting for TIA0`) beside it, or under
it when the label is long enough to take a row of its own (`CardsView.UnavailableChoice`); the card's other choices and Dismiss stay
as they were.

A card whose answer is underway (`CardRow.Answering`, #792) says so where its buttons are: one line, `Merge: pressed by cli at 20:35,
waiting on TIA1's PR #7 being merged` (local time; no `waiting on` part when the node names nothing), the same wording
`CardAnswering.Line` gives `pilot cards` (plain and Markdown, under the card's words) and the TUI. Every node-bound button of
that card is dead while it is set: both choices and Dismiss (and **Pair**) draw as words with no hit, the choice
pressed reading `Merge …`. A card's refusal is not drawn beside that line. A kept refusal (what the node said to the last
press) is dropped as the panel is built when the stream shows the card **closed** (gone from the open cards, or held closed
under the pointer) or **answering**, and when a closed card comes back open if the refusal had been drawn, so an open card never
keeps a "was refused" about a state it has left. A refusal that lands after the change (the node's reply beating the stream: a
choice that closed its card first and was refused, or this press's own answer ending refused) is kept and drawn: it is the
outcome of the press that made the change. An ok answer is never a refusal: a press that joined an answer (`already on its way,
started by cli at 20:35`, `already answered by cli at 20:35`, recognised by `CardAnswering.IsJoined`) clears an older refusal
and is logged by the GUI and TUI as `joined: ...`, not `done`; `pilot answer` (and so the MCP `answer` tool) prints the same
`joined: ...` line under its `ok:`.

A node the window cannot reach (its stream is down: the same `Connected` the Fleet page shows) leaves the panel with its
cards, which may be long answered and cannot be commanded now (#325). In their place, at the foot of **For you**, one dim
line per such node reads `DE1 is unreachable since 10:31 · 3 ringing, 2 for you held` (the time is today's clock, or the
day before it; `NodeFeed` stamps `DownSince` on its first failed open or drop, and clears it when the node answers). The
counts are those of its last-known open cards. The panel's own summary and Home's **Waiting** count the nodes that answer
only. A long node name is cut with an ellipsis, the whole line on hover; a click opens the Fleet page with that node's row
selected. When the node answers again its cards come back from what it reports, and the line goes.

The flights of such a node are its last-known rows, and **Home** and **Flights** say so from the same state (`FleetPages.Merge`
sets `FlightLine.Stale` from the feed's reachability, once per node per merge): the Home chip reads `ORB2 · stale (DE1
unreachable)` on a grey chip, the list row and grid card carry `stale (DE1 unreachable)` in their state line, the map greys
the node's routes and its continent's name with `(unreachable)` after it and a plane's hover opens with the stale mark, and
the flight's page has a wrapped line saying why its buttons are dead. A stale flight is not counted in Home's **Flying**
or **Waiting**. Its action buttons, the page's **Merge**, its transcript buttons and the menu's node commands are dead
(drawn, not live; the menu entries disabled with the reason on hover); opening the page, a PR, a folder or copying a code
stay. The marks go when the node answers again.

**The Chat page** (#207, Ctrl+2) is the conversation with the node's watchtower, in the window, where a command bar once was.
It is a page of the rail, not a dock under the right panel: the panel is 300 units wide, a conversation with tables of
output and Markdown replies wants the page's width, and a page keeps its own scroll and the keyboard the way Sessions' say
bar does. It reads the chat feed (`NodeClient.GetChatAsync`, above) while it is the page shown, pinned to its end until
scrolled up (**Jump to end** returns), reading only what came after the last entry it holds every 2 s (a message just sent
asks for a read at once); leaving the page stops the reads and coming back resumes after what it kept. What it shows:

- the person's messages (`you`) and the watchtower's replies in full Markdown, never folded at 40 lines as the Sessions
  page's are; the node's own notes dim;
- each tool call as one folded line (check, tool, what it does, when), a click unfolding the command and its output: the
  Sessions page's own rows, through one `TranscriptEntryView` that both pages build their rows from;
- **links in the watchtower's words** (PIL1860, `ChatLinks`, one pure rewrite of the text before it is parsed): a card (`pilot://card/<id>`, with `?node=` for another node) opens that card in the For you panel, a PR (its GitHub URL or `owner/repo#n`) and any web address open in the browser, and a file (a full path, or a path in a repo, with an optional `:line`) opens in an editor at that line: VS Code's `code --goto` where `code` is on the PATH, else Notepad, `open -t` or `VISUAL`/`EDITOR` (`EditorOpen`). A file is never run and never handed to the shell, so a `.ps1`, `.cmd`, `.bat`, `.exe` or `.sh` opens as text; a relative path is looked for in the distinct repo checkouts of this node's flights and opens only when exactly one holds it, and a file that is missing, on another node's chat, or in several checkouts is said in a toast. What leaves the app reads with the away mark; a card does not, and a fenced block or an existing link is left as it is. The Sessions page's transcript has none of this;
- **Chinese, Japanese, Korean and the symbols a tool prints** (⎿), here, on every other page and in the buddy's card: what the bundled
  DejaVu Sans lacks is drawn from the machine's emoji face, its symbol face or its face for that script, asked in that order
  (`WindowFonts`; `gui.log` and `buddy.log` name the faces found at the start). A character no installed face has is drawn as nothing,
  not as a box. The file of a face is mapped and opened once in a process (DIR.Lib 14.15), and every face asked on the way
  to the character is opened. In a window that has drawn only Latin text, the first Chinese character allocates about 3.2 MB and the first Korean one
  about 4.0 MB (Windows x64; 59.6 and 85.9 MB on DIR.Lib 14.14). The script face's own share, over the UI face and that face alone, is about 0.6 MB of
  msyh.ttc's 19.7 MB and 0.5 MB of malgun.ttf's 13.5 MB (`FontFaceMemoryTests`). A mapped
  font is replaced by a new file and never written in place, which an update does already. A Chinese or Japanese line breaks between any two characters, but not before a closing mark such as a comma; the rule is DIR.Lib's (`DIR.Lib.UnspacedText`, since 14.14), used by its Markdown and by the views here that wrap their own text.
  A character other than an emoji that the window has not drawn before has its place at once and shows a moment later, while another thread
  makes its picture (SharpAstro/SdlVulkan.Renderer#256). The window's own thread still makes an emoji, and the buddy's own thread every
  character: those show in the next frame at the latest, and the buddy rests after a few frames (`RasterizeGlyphsInBackground` in `BuddyHost`).
  What an input method composes is drawn underlined where it is typed, with its candidates under it: SdlVulkan.Renderer does that for the window's
  fields and the buddy for its own box (`BuddyChat.Composing`), since SDL is told that the program draws it (`SDL_IME_IMPLEMENTED_UI`);
- **● working…** while the watchtower is on a turn, **● sending…** while a message is on its way; while a turn runs a **Stop** button
  beside the box (its place kept, so the box never moves) and **Esc** in the box stop it as the CLI's Esc does (`session-interrupt`,
  #1848), leaving the box's text; **stopping…** and **stopped by you** are said from the node's page, never from the click, and a
  refusal is said under the box in the node's words;
- a rule where a fresh watchtower began (`A fresh watchtower started: its brief changed`);
- what was said and not yet taken, dim under the messages (`queued · not read yet`);
- a question it asked, with its choices as buttons: a click says the choice to the watchtower, as typing it would;
- a message about a card (#400: the `CardContext` block the node's `tell card/<id>` makes, then the person's words) as the
  card's short quote (`> card c1: title`, and its detail cut to a line) followed by the words, never the whole block
  (`ChatView.AsQuoted`).

**Chat about this** (`ChatView.Attach`) holds the card, with its node, as a quote above the box (id, node, title, two lines
at most) with a **Drop** to let it go. While one is held, Enter sends the words through `OnSendAboutCard`
(`ChatCommands.TellAboutCardAsync`: `tell card/<id> <words>` on the node the card was raised on, so another node's card is
told to that node's watchtower; one that this machine is not paired with is refused in the chat) and the card is dropped with the message; a
choice button's answer never carries it.

**Another node's card** points the page at that node (`ChatView.SwitchTo`, `Node`; null is this window's own): what is held
is dropped and the page reads that node's chat feed from the start (`LoadOn`, its client through `FleetClients.For`), and typing
goes through `OnSendOn` (that node's grant; without one it is refused in the chat's notices, and
such a card has no live **Chat about this** button). The header then reads `watchtower · SE1` with a **This node's
watchtower** pill back (`chat:back`) in place of New watchtower, which restarts this node's only. The rail's Chat, its chord
and the panel's foot always open this node's chat. pilot-tui wires the same.

**While no watchtower runs** (`ChatPage.WatchtowerDown`, #2301) a row sits between the feed and the box, outside the scroll, with
the node's words wrapped whole (`WatchtowerWords.Sentence`) and **Start it now** beside them (`chat:start`,
`ChatCommands.StartWatchtowerAsync`, the node's `start-watchtower`): it reads **Starting…** while the node has it, a refusal is
said under the row. The button is there only where a start can be had: none while one is under way, with a reboot asked for or on a
node that keeps none. The header has no New watchtower then, as there is nothing
to stop, so its confirm is asked only of one that runs. Another node's chat shows the words without the button, since a message
there starts it. The row goes when the page says it runs; a node that sends no standing shows the page as before. The Tasks
panel's head and foot say the same sentence, from this window's node row (`CardsScreen.Down`), in place of "not running" and
"no watchtower is running; a message starts one".

The box at the foot sends through the node's `tell` (`ChatCommands.TellAsync`, as the panel's box did): **Enter** sends,
**Shift+Enter** (Alt+Enter, for a terminal that cannot tell Shift) starts a new line. DIR.Lib's text field is a single
line, so `ChatComposer` keeps the lines before the one being typed and shows them above the field, read-only: Backspace
on an empty line takes the line before back into the field, and a paste of several lines lands as several. Moving the
caret up into an earlier line waits for a multi-line field in DIR.Lib. Enter clears the box at once and the
message shows as a pending `you · sending…` line; messages sent meanwhile queue behind it (`you · queued N`, with Drop) and go
one after another, each to the node it was sent for, whichever page is shown. A delivery that was refused or threw stays as a
`you · failed` line with the node's words and Retry (again, at the end of the queue) and Edit (back into the box, and its card
back into the quote when none is up); it is on its node's page until then. A refused choice or restart is said in red until
the next send goes through. A snapshot or capture has no node to tell, so the
page shows no box and no buttons there.
The **Fleet** page shows the maintenance mark on each row that answers (nothing for a node not reached, whose last word would read as now), and the row's dump line ends in it.
The **Fleet** page shows the maintenance mark on each row that answers (nothing for a node not reached, whose last word would read as

The **Background tasks** page (Ctrl+6) is the node's jobs: running first, then those waiting in the order they will
start, then the ended, last ended first. Its header counts them as the Flights header does, an icon and a number for
each (`15 jobs  🔄 4  💤 1  🕓 2`: running, paused, queued, and 🏁 for the finished that In play hides, a click that shows
everything), with the whole line in words as every count's tooltip and the ? card's row of marks naming the icons; 🔄
and 🕓 are the rail's own glyphs for a running and a waiting job. Each row has the job's command, whom it wakes (the flight and leg, a session,
or a terminal), its state with what it is doing, waits on or came to, when it started and how long it ran; a job that
ended without its owner being told says so. The selected job shows its folder, log and timeout beside the end of its
output (its last 200 lines, read from the node every 2 s while selected), with **Pause** while it runs and **Resume**
while it is paused (a paused job reads *paused*, since when, here, in `pilot jobs` and on its flight's page), **Cancel** while it runs or waits,
**Its session** (the transcript of the session it wakes, from when it was handed over) and **Open log**; its
right-click menu adds its folder and Copy entries. The title of a card about a job, and the job a stray card names, open it here; a job the node no longer keeps is said in a notification that it no longer lists it.

**One window for the fleet.** Sessions, Flights, Background tasks and the cards panel are every node's at once, not
only this window's: the feeds the Fleet page already keeps (this window's node, and each node this machine is paired
with, one stream each) are merged into one list per page (`FleetWatch.Pages`), and a node heard at two
addresses, or this window's own heard again on the LAN, is counted once by its stream. With more than one node every
row says whose it is: a **Node** column (`SE1`, the machine prefix, else the machine's name), and a card's `RING` or
`for you` line ends in its node. Each header then carries the node selection as pills: **All nodes** (the default), or
one node, or several (a click adds or takes one away). It filters every page and the cards panel alike, the Fleet page
too, and is the window's own, kept in memory for as long as it is open, so switching pages keeps it. The selection on
Sessions follows the session as rows of several nodes interleave (two nodes' rows may share an id, so another node's
row is keyed by its node as well). A row's buttons, say bar, archive, card answers and Cancel go to the node the row came
from, with the grant `pilot connect` saved for it (`FleetClients`: this window's own socket client for its node's rows, one
`NodeClient.Remote` per other endpoint, cached). Whether a node can be steered is this window's node, or a grant held
and not since refused: the fleet tick (every 5 s) re-reads the grants, and a node that answers a command with 401 or 403
(its grant was taken back) is not steered until something else is held for it. Its rows go with the next look, as it shows
this machine nothing any more; until then their say bar, Stop, Archive, Cancel and answers are disabled: the
say bar and the row menu say *Pair with LE1 to steer*, and a **Pair** pill stands there (and in place of Cancel on
Background tasks), running the same ask as the Fleet page's. A node this machine was never paired with has no rows on any
page but Fleet. There is no second window per node. The new-flight wizard stays this window's
node's. pilot-tui shows the same merged pages.

A leg's name says what it is for wherever the window draws it (#954): hovering it shows three lines, the leg's name and the first sentence of its goal, its state (with its steps and go-arounds), and its flight. One component (`LegName`, with `LegText` for a name inside running text and `LegWords` for the rule of which words name a leg) builds every one, so Sessions, Background tasks, Flights, Repos, Spend, Home, the cards and the chat say the same words. `LegNameSweepTests` walks every swept page and fails, naming the page, state, text and leg, when a leg name is drawn without its tip.

### Controls: the library's, and what pilot still draws itself (PIL1288)

**The rule.** Pilot calls DIR.Lib's controls and draws none of its own: `Builder.Button` (Standard, `Accent` for a view's one main
action, `Destructive` for the confirm of a destroying one, `Subtle` for chrome icons), `Builder.Switch` for on/off,
`Builder.Segmented` for one-of-few, `Builder.Chip` for a removable or filter chip. A look the library lacks is a DIR.Lib
issue (`pilot follow-up SharpAstro/DIR.Lib`), never a new fill in pilot. `Palette` therefore has no button or pill fill: a
control pilot still draws takes `UiThemes.Neutral(p)` (the library's neutral control fill and hover) or `UiThemes.Lit(p)`
(the chosen one), and `UiThemes` is the one place the palette becomes DIR.Lib's `UiTheme`.

**The guard.** `EveryTextButtonIsABuilderButtonTests` (`Category=Invariant`, listed in `GuiInvariantTraitTests`) scans
`Pilot.Ui` and fails on a `Builder.Text` made clickable with a `HitResult.ButtonHit` (`.Clickable`, `.Follows`, `.Pressable`)
that is not in its `NotAButtonSites` list; every entry there says why and the list may only shrink. The scan is DIR.Lib.Testing's
`HandMadeTextButtonScan` (SharpAstro/DIR.Lib#395), not a copy of tianwen's scanner; its `Unlisted` and `Stale` lines come in the pasteable
`("File", "hit")` form. `AccentPaletteTests` holds 4.5:1 for every button,
switch label, segmented bar ink and card choice pill (`CardsView.StatusInk`) against its fill, in Standard, each accent and Night.

Choices are never a Button that flips between Accent and Standard: a filter or a pick is a `Builder.Chip` (on = chosen), a
bool is a `Builder.Switch`, one-of-few is a `Builder.Segmented`. The scanner also follows a `Builder.Text` held in a local
(`var node = Builder.Text(...); node.Follows(new HitResult.ButtonHit(...))`).

**What pilot still draws itself, and why.** Most are a `NotAButtonSites` entry with its reason; the last group is drawn in ways the
scanner cannot see (a `SlotHit`, a hit passed in as a variable) and is named here only:

- **Links** (link ink, a hover tint, they open another page, a flight, the browser or a list): the cards' commit, idea,
  leg and Remote Control links, the flight, PR, session and review links of the Repos, Flights, Ideas, Fleet and Pull
  requests pages, the transcript's agent and answer links. Not buttons: a link is not a Standard grey.
- **Glyph marks with no label**: the about card's close `x` and its Restart light, the wizard's close, the Repos sync clear, a linked thing's
  remove mark, the Ideas board's drag handle, the open-in-the-browser arrow of a PR link, the card's copy-id mark.
- **Disclosure rows**: the cards' Handled and Detail folds, the transcript's fold, the Fleet page's hidden-nodes line.
- **Chips and drop-down triggers**: the Designs versions chip, the map's zoom readout, the transcript's agent chips and
  its `+N more` menu.
- **A row of a list or rail**: the terminal rail's page entries.
- **Tinted status pills**: the merge, review and choice pills of cards and PR rows (green passing, amber pending, red
  failing), `CardsView.ChoicePill`. DIR.Lib has no tinted look yet: SharpAstro/DIR.Lib#396.
- **Not seen by the scanner, so not in the list**: the Settings range pair cells (a segmented control in all but name, on the
  Settings page's own pair editor) and the transcript's agent chips.
- **Night's control tweaks**: `UiThemes` sets darker control fills and a pure red ink for Night, so its button inks read
  4.5:1 (the library's derived greys are too light for a red-only palette): SharpAstro/DIR.Lib#397. The status pills of a card take the same ink,
  on fills of #370000 or darker.

## The desktop cat

`pilot-buddy` is a small transparent, borderless, always-on-top window with no taskbar entry (DSN-2 v5): Grump sleeps on a cushion in a corner,
opens one eye on hover with the fleet summary, peeks at the sessions on a click (or opens the one-line chat under its bubble while it speaks), and
shows the settings on a right-click. A ring card wakes it (an ask, or trouble in red), a merged PR or landed flight is good news for 10 s, and a
failure left open keeps its face grumpy while it sleeps. It reads the node's event stream as the GUI does and chats through the node's own verbs.
One per desktop (`InstanceGate` `pilot-v2-buddy`); it draws only on a change and on its breathing step, sleeping on the SDL event queue between,
and logs its frames and `AlphaPresentation` to `buddy.log`. Where it sits (a corner, per monitor) and what wakes it are in `buddy-settings.json`.
`pilot-node autostart install` also starts it at logon (Windows) when `pilot-buddy` sits beside the node. `pilot-buddy --capture <out.png>` opens
the window over a backdrop, writes the screen under it and exits, for the GUI lane.

**Show the cat**, first in the Desktop cat section of the Settings page, switches it off and on (`"on"` in `buddy-settings.json`, on unless it says
otherwise). Off, the cat leaves, one that is started all the same (as at logon) ends at once, the node's toasts are as without a cat, and the
switch is all that is left of the section. On, the window starts it and the section is back, with every other setting as it was. The file is written first
and the cat follows it. One that runs on from before an update does not know the switch, so its window is closed when it has not
left after three seconds.

## The TUI

`pilot-tui` is the same dashboard in a terminal, over SSH as well as locally: the GUI's own pages and panels
(`Pilot.Ui`), their DIR.Lib trees arranged in terminal cells by Console.Lib (`CellMeasureContext.PixelAuthored`)
instead of painted on pixels, so a row, a button or a why field is the same node on both. The keys are the GUI rail's
Ctrl+digit order, as **Ctrl+digit** chords (which work whatever has the keyboard) and as plain digits (which are text
typed into a focused box, the chat's or the say bar's, and only a key with no box focused): **1** Home, **2** Chat (its box focused), **3** Sessions, **4** Flights, **5** Repos, **6**
Background tasks, **7** Fleet, **8** Settings, **9** Pull requests, **0** Ideas, and **$** Spend (Ctrl+Shift+S is not told
apart from Ctrl+S in most terminals). **Ctrl+S** is the say bar, **Ctrl+T** the chat with the watchtower (the box
focused), Alt+Left, Alt+Right and Backspace walk the history (Backspace is an edit key inside a box), Up/Down select a
row on a list page and Enter opens it (a session's transcript; Escape goes up), a click on a cell runs what a click on
the pixels would, **d** shows **Designs** (a plain key like **q**, since every digit is taken and Ctrl+Shift+D is not told
apart from Ctrl+D in terminals; it is text inside a box), **n** shows **Notifications** (a plain key for the same reason: Ctrl+N
is the For you bar's own toggle and Ctrl+Shift+N is not told apart from it), **p** opens a pairing that waits, where its codes are typed, **q** and **Ctrl+C** quit
(**q**, **n** and **p** are text inside a box). The watchtower and cards panel is the **For you bar**, as in the window (DIR.Lib's notifications
component) and has three states: collapsed (only the edge strip, a thin full-height column on the window's right edge, and new cards and events show as toasts), open over
the page's right side, and docked (a panel beside the page, which is laid out in the columns that are left, with no strip; a window too narrow for that
opens the bar over the page). The strip's column is reserved while the bar is unpinned, so the page never reflows when the bar opens over it. The pin in the bar's header switches over and docked. The strip's edge is tinted amber while a card rings or
needs you, the accent when something new arrived, and neutral otherwise, and it shows the needs-you count (a bell when nothing does). In the window, unpinned, the bar behaves as Edge's vertical tabs do: a pointer resting on the strip
opens it over the page (150 ms), and it collapses 400 ms after the pointer leaves the bar or the window, unless a field of the bar has the keyboard or a menu it opened is up. **Ctrl+N** or a press on the strip opens it held, so it stays until
Ctrl+N, **Esc** (a field of the bar, a menu it opened and a layer the page has open, such as a transcript, each take the key first, in that order, and the bar collapses only on an Esc none of them takes) or a press outside; unpinning a docked bar leaves it open as if hovered. A hover open or close is never written to `gui-settings.json`, and an unpinned bar starts as the strip after a restart.
The terminal has no hover: **Ctrl+N** and a click on the strip toggle the bar. The rail's
Notifications entry is the one bell (the count, amber while a card rings) and opens the Notifications page: what needs you, then
everything that happened, newest first. `--node host:port` flies a node on the LAN, as everywhere.

A **page bar** (`TerminalRail`, built from `PilotChrome.Pages`, so a page added there shows here with no second list) runs
along the top: one entry per page (13 of them), each 8 cells wide, its glyph and its key, the open page on the selected-row background, and a
click on an entry shows the page. The glyph is the page's emoji where the terminal draws it two cells wide, and the page's
initials otherwise (**B!** for a failed job, **I3** for three noted ideas, **Fl** and **Se** for Flights and Settings; the initials are the terminal's own, the
GUI's rail draws every page's glyph in both palettes, recoloured into the night reds at night). `--glyphs auto|emoji|initials`, or `PILOT_TUI_GLYPHS`, picks the mode; auto
chooses emoji under Windows Terminal (`WT_SESSION`), VS Code, WezTerm, iTerm2 and kitty, and initials elsewhere. An entry whose emoji
changes is drawn blank for one frame, because Console.Lib's cell buffer would flush only the changed half of two emoji sharing
a high surrogate (SharpAstro/Console.Lib#47).

In a terminal under 104 columns, which 13 full entries need, every entry is 5 cells wide instead, and Ideas, the one with a
count after its glyph, 6 (the glyph's area shorter, so a long glyph such as the ideas count is cut), which keeps all 13 on screen
and clickable down to 72 columns (`TerminalRailTests.UnderOneHundredFourColumnsAllThirteenEntriesStayOnScreenAndClickable`); the
width is fixed for a given terminal width, so the bar does not shift.

The **Designs** page (list and a design's page) is shown in pilot-tui too. A design's page embeds the prototype's own tree
(`Player.BuildTree`, sized from the left column's share) as a node of the page's tree, so `CellLayout` arranges it with the page
and a click or key reaches a goto, a button or a field as on any page; there is no PNG strip, the screens are a wrapped row of
named buttons (`designs:screen:<id>`) with the current one active. The terminal wireframe sweep covers the list and a design's
page at 80x24, 100x30, 160x44 and 250x60.

The **terminal's title** (`TerminalTitle`, set through Console.Lib's `ITerminalViewport.Title`, which restores it on exit) reads
`pilot · <page> · <node>`, led by `(N) ` when N cards wait on you, so a tab shows what is open and that something needs you. The
page is the rail's label; the node is the one chosen on Chat (else `fleet`), or on any other page the one picked in the header
(several picked: their names joined by `+`; none, this node); N is the cards panel's own count of open rings and cards for you, less the ones you have just dismissed that the node has not yet closed. Pilot writes no escape itself.

The views moved into `Pilot.Ui` (DIR.Lib only, no SDL) for it: the GUI paints `Render`, the TUI arranges `Tree`, and the
selected row states itself as a background as well as a focus, since a terminal paints no focus of its own.

The terminal is driven by the keyboard, which rests on no word, so the selected row on Sessions, Background tasks and Flights also shows its leg's three lines as a detail line (`LegName.DetailLine`, drawn in the cell form only, as the window has the hover): above the say bar for a session, in the job's details for a task, and in the selected flight's details for its flying leg, else its failed one, else its next. It wraps, ends in an ellipsis with the whole on hover, and keeps its room, so the list does not jump as the selection moves. The detail line is for the keyboard; a pointer resting on a leg name in the terminal gets the same tooltip as the window.

## The watchtower

The node keeps one watchtower session, `<machine>-watchtower`: a background session with Remote Control on, so you
reach it from claude.ai or a phone, in its own folder (`%LOCALAPPDATA%\pilot2\watchtower`, or `--watchtower-folder`,
`PILOT_WATCHTOWER_FOLDER`). It is briefed from the node's state (flights, legs, open cards, what it may and may not do),
never from an earlier watchtower's conversation, and the node says every Ring and For-you card to it as it opens.

**Pilot decides Remote Control for its own sessions, and only the watchtower has it** (#2242). Every other one is started
with `--settings {"remoteControlAtStartup":false}` (a designer's guard settings hold the key), so it stays out of the
Claude app's list whatever the person's Claude Code setting, which is not touched. A resume passes it again.

**How the phone reaches it (PIL1861).** The watchtower is a print-mode stream-json process (PIL855), and `claude -p --remote-control` is accepted but does nothing there (probed on Claude Code 2.1.348, `Pilot.Node.Tests/Fixtures/RemoteControl`). So the node asks for Remote Control on the stream itself: once the process is up, before the brief, `StreamSession` writes a `remote_control` control request, and Claude Code answers with the session's link. The link is `SessionRow.RemoteControlUrl` on the watchtower's row, so the GUI's watchtower panel shows it as it shows any session's. A resume after a crash and a restart on a changed setting start a new process and ask again; a compaction is a turn of the same process and keeps the link. The link belongs to the Claude account that this machine was signed in to when the process started, and another account cannot open it. So the node compares the account of its usage figures, which it reads every minute, with that one: once they differ, the old link leaves the row, and at its next idle the watchtower is started again on `--resume` of the same session, which gives it a link of the new account, on a node with nothing to watch too. It is told nothing then, so that costs no turn, and it keeps its model: a switch still to come is made afterwards, and told. Signed in to the first account again before that, its link is back and nothing is restarted. A restart whose start fails, this one or one on a changed setting, is tried again after the retry time, on the same session and the model it ran on, on a node with nothing to watch too; a switch is made after that. A process that starts and then ends at once is a crash like any other, though: it is tried again after the retry time, with nothing to watch too, and left alone when the same thing keeps happening.

**It comes back by itself (#2301).** A stream watchtower that ended with nobody asking (an update or a restart of the node, a crash) is resumed at the next look on `--resume` of the same session, with nothing to watch too, whatever the pace of the 5-hour window. Only a limit the account has really reached (an open usage limit, the model's own cap, or figures reading the 5-hour or 7-day window at 100 % with its reset ahead) or a standing reboot request holds it; one Handled line says so and names the time. One whose brief an update changed starts fresh at that same look, under the same hold, once there is something to watch. A node that never had one, or whose last one was ended on purpose, starts one only when the whole start gate lets it. While the machine is made ready to reboot, the restart waits. A turn the person begins on the phone reaches the session past the node's stdin: the stream session counts it as a turn of its own (`TurnTiming.NotTheNodes`), left out of the chat's answer times since its start is not known, the chat shows the message from the transcript as the person's, and `PersonsWord` reads it as it reads a message typed in the GUI. Remote Control needs a claude.ai login, and an `ANTHROPIC_API_KEY` in the environment makes Claude Code use API-key auth instead, so where the Claude profile's `.credentials.json` holds a login (one not past its refresh token's expiry) the node leaves the key out of what it starts; with no such login the key stays (#2242, `ClaudeLogin`). A refusal (an organisation that turns Remote Control off, no claude.ai login) leaves the row with no link and is logged as `Remote Control was not given`. The node raises one For-you card with Claude Code's own reason (`watchtower-remote-refused`; the watchtower is not told of it, and a grant closes it; it advises `claude auth login` only where the reason is about the account), the row carries the reason as `RemoteControlRefused`, and the watchtower panel shows it where the link goes. The pushes then fail as before and the push-unsent card says why.

**How it stands while down (#2301).** One read-only method says it, `Watchtower.DownNow`: since when, why it ended, whether a start is under way, and when the node starts it (the end of the hold, the retry time, or the next look), or what it waits for where that is no clock time (a reboot, a parked start, nothing to watch, `--no-watchtower`). It rides `WatchtowerHealth.Down` on the node's row and `ChatPage.WatchtowerDown`, both null while it runs and from an older node. The words are written once, in `WatchtowerWords` (`Pilot.Commands`): the answer to a `tell` that started none, the done-checked answer, `pilot status`, `pilot nodes`, the Fleet page, the buddy's line and the summary of the Handled `watchtower-waits` line take them from there. A start is said to be under way only while a process is being started, until it is up or has failed. Where the person's message starts it, the words end with that (`a message from the person starts it at once`, `WatchtowerDown.MessageStarts`). The buddy's chat keeps its input on then, with the words over it; else the input is off and the words are its text. Either way they take their room from the answer's scroll area, which keeps three lines at least, so the cat's window is no taller for them; words longer than that room end in an ellipsis with the whole on hover.

| When | The node |
| --- | --- |
| there is something to watch (a flight not landed, a job running or waiting, a ring open) and none runs, or it ended or failed | starts a fresh one (a Handled line says why) |
| nothing to watch and no UI connected | starts none; one already running is stopped once it has been idle 15 min with no flight, job or ring and no UI (GUI or TUI, local or over the LAN; a CLI or MCP call is no UI) connected, counted from when the last UI left or the last flight landed (a Handled line, and a `stopped by the watchtower: quiet: ...` reason in the session ledger). |
| a flight is in the air, or on a node with no flight a UI is connected | keeps it live, never stopped for quiet, so a message to it is relayed into the live process, not resumed; a UI connecting or a flight in the air starts one when none runs, with no card to wait for (resumed in place only when cards are untold and it is warm); a live idle watchtower is relayed to directly over its intercom, falling back to the resume when there is no live endpoint, and a flight taking off or a job or ring starts one briefed from the state |
| it is running on a brief that has since changed (a node restarted after an update, or the node's own brief settings changed) | stops it and starts a fresh one before saying it anything, with a Handled line (`its brief changed since the node started it`). A say resumes the same session, which keeps the brief it had, so only a fresh start carries the new one. After a restart of the node a say to the ended row of one with an older brief is refused; a `tell` starts the fresh one. The node records a fingerprint of the brief's fixed part (its template and rules, not the flights and cards it lists) in `watchtower-brief` in its data folder when it starts a watchtower, so a restarted node still compares; one with no record is taken as started by an older node |
| idle 50 min with more than 100k of context, or past its share of the window (`watchtower-compact-share`, 60 by default), or after a long chat (`watchtower-chat-messages`, 40 by default) | compacts it (see Compaction), and replaces it by a fresh one when it is still past its share once the compaction has settled (5 min: the context the node reads is the last turn's, so it is the old size for a while after `/compact`). It is replaced once only: still past its share after that, a `watchtower-still-full` For-you card says so, with what the replacement came to, and the node leaves it alone until it reads under its share, when the card closes. The last compaction shows on its session row |
| a message is said to one that is not live | starts it first and says the words once: the person's whatever holds the node's own start but a reboot, anybody else's only when the node would start it itself |
| stopped by the usage limit | a For-you card until the reset, then resumes it |
| it cannot be started | rings with why: Claude Code starts no background session in a folder never trusted, so run `claude` in that folder once and accept the prompt |

It may answer go-around, resume and nudge cards, say things to workers, dismiss what has passed, and plan and start
legs; the node refuses a merge or a landing from it, a card's included. The CLI knows a command came from a Claude
session by `CLAUDE_CODE_SESSION_ID` and sends it under that session's name. A session the node resumes keeps Remote
Control on if it had it.

It runs outside every repo, so it lacks what a dev session gets from its checkout; four gaps are closed (PIL1862):

- **A repo by name.** `--repo` of `issue create` and `flight create` takes a repo's name or `owner/name` as `pilot repos`
  lists it, on this node and over the LAN. A value that is not rooted and names no folder from the caller's is sent as given, and
  the node finds the checkout among its own repos (`RepoByName`); an unknown name is refused naming the known ones. A path works as before.
- **House rules.** The rules' `## Acting in a repo` section tells it to read the repo's CLAUDE.md files (checkout up to the
  drive root, with their `@` imports) and PILOT.md before it acts there. The text names no repo, so the brief's fingerprint
  does not move with the repos the node has read.
- **Memory.** The same section points it at the dev memory of that checkout, `<config dir>/projects/<checkout path with every
  character that is not an ASCII letter or digit turned into '-'>/memory/MEMORY.md` (`ClaudeProjectFolders`, with the config dir
  `CLAUDE_CONFIG_DIR` or `~/.claude`), and has it write an owner's standing rule said in the chat there, in that memory's
  format. The stream watchtower's file tools on such a memory folder are allowed without a prompt, as are those inside its own folder.
- **Builds and tests.** `pilot run` runs where it is called, the watchtower's folder, so the rules send builds and tests through
  `mcp__pilot__run` with `--cwd <the plane>`.

```bash
pilot tell <text…>                             # to the watchtower, whichever session it is now
pilot tell --card <id> <text…>                 # the same, about a card: its whole context goes ahead of your words
pilot tell --attachment <file> <text…>        # with a picture (png, jpg, jpeg, gif, webp or bmp, at most 10 MB); works with --card too
pilot watchtower start                         # start one that does not run, on its conversation
pilot watchtower restart [why…]                # a fresh one, briefed from the node's state
pilot order <text…>                            # a standing order the node keeps; prints its id (o1)
pilot orders                                   # the orders that stand now, with their ids
pilot order done <id>                          # retire one
pilot ring <subject> <title> [--detail …]      # a card that needs the controller
pilot flag <subject> <title> [--detail …]      # a card for them, no push
pilot handled <subject> <line>                 # a Handled line
```

`pilot-node --no-watchtower` keeps none.

**A message starts it (#2301).** A `tell` (about a card too, the done-checked one and the node's own after a press) to a
watchtower that does not run starts it first (`Watchtower.BringUpAsync`): on `--resume` of its conversation, or a fresh one when
the brief changed or there is none. The words then reach it once, and a repeat of the same request id is the same delivery. The
person's own message is their start, as the button is: it clears the failures and the parking, and only a standing reboot request
holds it. A message from a session, a program or a remote device is held as the node's own start is (the hold, the retry time,
the parking) and is answered with how the watchtower stands. A start that fails is answered with why and when the node tries again.
A `say` to its session goes to the stream after a restart of the node too, never to a background copy by `claude --resume`, and one
that was ended on purpose is not woken by it. `start-watchtower` (`pilot watchtower start`, the person's alone, refused remotely)
is the same start with no message, and says so when one runs already; `restart-watchtower` stays the fresh one.

**The tools it really has** (PIL1862). Claude Code drops a tool that a `permissions.deny` rule of the user's settings names from
every session, the watchtower's too: SE1's deny list held `mcp__pilot__answer` and `mcp__pilot__flight_merge`, so its presses
failed with "No such tool available" while its rules told it to press every card with them, and nothing told the person. The
node now reads each `system/init` line of the watchtower's stream (its `tools` and each MCP server's name and status; nothing
is stored) and compares the `mcp__pilot__` tools its rules text names with them. With pilot's server `connected` and tools
listed, one For-you card (`watchtower-tools-missing`, one per node, updated in place, never a new one per restart) names each
missing tool, says that a deny rule in your Claude Code settings removes it (naming the rule when the node can read the file),
and offers the choice: remove the deny so the watchtower can press, or keep it and press those cards yourself. A server that
reads `failed` says it did not connect instead; a `pending` server or an init with no tools says nothing. The card closes when
a later init lists every tool. The node never removes a deny, and the watchtower is told to leave a press it lacks the tool
for to you rather than make it another way. `pilot-node setup`'s Claude Code permissions line also names the deny rules that
shadow a tool the watchtower uses, and its fix never touches them.

**Standing orders** (#782) are what the controller tells the watchtower that must outlast it: a hold on a flight or repo, a
scope rule. The node keeps each as a note with an id (`order node <text>`, kept like any note, so it survives a node restart),
and every fresh watchtower's brief lists the live ones under `## Standing orders`, ahead of `## Where things stand`, with a line
telling it to record any such order with `pilot order` and to read them before acting. `pilot order done <id>` retires one
(`order-done node <id>`); a retired order is gone from the next brief, and its id is never reused. The watchtower and the person
may both use the three commands (a flight's own planner, worker or reviewer may not: they read repo and PR content), and the MCP tools follow (`order`, `order_done`, `orders`). Orders are not part of the brief's
fingerprint, so giving one never replaces the live watchtower. The wire adds the optional `Id` and `RetiredAt` to a note and the
verbs `order`, `order-done` and `orders`; an older client ignores both and shows a retired order as its own note, and an older node answers "knows no verb order". An order whose text starts with the word "done" is quoted (`pilot order "done with TIA2000"`), or it is read as retiring an id. The brief lists each order with who gave it, capped at 500 characters one, 20 and 4000 in all.

**`tell card/<id> <words…>`** (`pilot tell --card <id> <words…>`, #400) says to the watchtower, as the person's message, the
card's whole context and then the words, so it can act without looking anything up. The node refuses an unknown or closed card, and one that
is shown on its own machine only (`CardRow.ThisMachineOnly`), as every machine shows the chat.
The message opens with a plain-ASCII block, `[pilot card <id>]` to `[end of card]`: the node's machine, the card's kind,
subject and title, its detail, each choice numbered with its command (`verb target args`), its link, and the card's flight
(its legs, PR and review), then a blank line and the words. It goes the way a plain tell does, so it is the person's turn
(`ActingForPerson`). `CardContext` (Pilot.Contracts) composes it and `CardContext.TryParse` reads it back as the card's id and
title, a short quote and the words, for a client to show in the chat.

**A tell's picture** (`pilot tell --attachment <file> <words…>`, PIL1366, wire 32) sends the watchtower one image. The file is checked (an image, not empty, at most 10 MB) before anything is uploaded; a node on an older wire is refused in words, since it would drop the picture without a word. The upload goes to the node's attachments, and the tell carries its `<id>.<ext>` as `CommandRequest.Attachment`, plain or with `--card`. The node refuses an image it does not hold before anything is told, then tells the words (after the card's context for a card) followed by the picture's absolute path on the node and a line to open it with Read (`TellPictures.Line`; `TellPictures.Split` reads the id and extension back, with either path separator). `TellPicture` (Pilot.Commands) is the one client helper the CLI, the MCP tell tool and the GUI share.

**The node's own MCP endpoint** (#1385). The node serves the same server on loopback HTTP, `http://127.0.0.1:47732/mcp` (`NodeWire.DefaultMcpPort`, `McpRoute`), so a session it starts needs no `pilot mcp` process and no hand-over relay after an update. `McpHttp` answers one JSON-RPC message per POST through `McpEndpointSession` (Pilot.Commands), which wraps the same `McpServer`; a GET on `/mcp` (same gate as a POST: loopback, no `Origin`, a valid token, counted the same; 405 unless it accepts `text/event-stream`) opens the session's server-sent-events stream and holds it until the client goes or the node stops, with a `: keep-alive` comment every 25 s on a `TimeProvider` timer. A second GET for the same session replaces the first: the old stream ends and only the newest carries notices. No `Mcp-Session-Id` is issued, so a node that restarted between two calls answers the second as the first; the stream and the subscriptions are keyed by the session's name instead. The listener binds 127.0.0.1 only, takes a connection from a program of the node's own user alone (`OwnUserOnly`, see Hooks) and is skipped, with a warning in the node log, when the port is taken; a `--local-only` node (`PILOT_LOCAL_ONLY=1`) binds no MCP port at all. The gate (`OpenRoutes.AccessOf`) lets `/mcp` through on that port from loopback and treats every other route there as this machine's only, so the node's LAN-facing routes are not served unauthenticated on it; the route refuses a non-loopback caller or one with an `Origin` (403) and a call without a valid token (401). A token is the session's name and an HMAC of it under `mcp-secret` in the data folder, so it holds across restarts; the name gives the session's folder and id from the node's state, so calls are that session's as over stdio. A token says a name and is no proof of it: a tool is called for the session whose process holds the connection (`McpCallers`), and refused where that is none's. So on Windows and Linux a tool call goes by the name the calling process's row has now: after a `/rename` it runs under the new name, with that row's folder and session id. What is not a tool call (the resources and the stream) still goes by the name in the token, as a tool call does on macOS, where the process is not asked: after a `/rename` the old name has no row, unless another session has it, so that runs from the data folder with no session id, without the renamed session's plane. By either name, while two sessions share it, the newest row of the name answers. The per-session servers are dropped when their session row goes. `mcp-secret` and the `mcp-sessions/` configs are written owner-only (0600) on Linux and macOS. `initialize` over HTTP advertises resource subscribe and list-changed and tools list-changed. A `resources/subscribe` made over POST is answered on that session's stream with `notifications/resources/updated` (and `list_changed`) and on no other session's; a notice while no stream is open is dropped. The subscriptions are kept per session name in `mcp-streams.json` in the data folder (owner-only) and re-subscribed when the endpoint server for that name is built, so they outlive a node restart; the first poll after a restore only sets the baseline, so a change made during the restart gap is not told. The same file keeps the node version the session last initialized or streamed with: a stream that opens on a node of another version (a session with no recorded version counts as another) starts with one `notifications/tools/list_changed`, so after an update the session's tool list is the new node's. The commands run in the node process, so they take the session's id and folder from the row, never from the node's own environment or working folder. The setting `mcp-transport` (`http` by default, or `stdio`) is read when a session starts: with `http`, and the endpoint up, `SessionMcpConfig` writes the session its own config under `mcp-sessions/` with `type: http`, the URL and its bearer token; a node that serves no endpoint (port taken, `--local-only`), or runs where others have an account on the computer, writes the stdio config whatever the setting says. Those token files do not pile up: the disk sweep (`DiskSweep.PruneMcpConfigs`) deletes `mcp-sessions/<name>-*.json` once no session row of that name is left, and a resume whose recorded `--mcp-config` file is missing has the node write it again first (`ClaudeCliDelivery.RestoreMcpConfig`, `SessionMcpConfig.Restore`), so a pruned file never breaks a resume. `pilot-node setup` registers the person's own `pilot` entry as type http with the person token (probing the running node first, and keeping stdio under `--local-only` or `mcp-transport stdio`), and `--check` agrees with the node's own check. **The cat's tools are the node's too** (PIL1385): `buddy_say`, `buddy_point`, `buddy_state`, `buddy_sleep` and `buddy_memory` are served on `/mcp/buddy` (`NodeWire.McpBuddyRoute`, the same gate, 405 for a GET), by `BuddyMcpServer` (now in Pilot.Commands with the wire half, `BuddyWire`, `BuddyPipeName` and `PipeBuddyLink`) over `PipeBuddyLink` to the running cat's pipe, 3 s deadline; with no cat listening a call answers 'no buddy on this desktop' at once. Only the token of the session whose row is the watchtower's (`SessionRole.Watchtower`, by its row, not its name) is served there; any other valid token gets 403 and a log line. With `http` the watchtower's config (only when a cat is installed beside the node) names `buddy` as a `type: http` entry at that route with the watchtower's token, so the tools stay `mcp__buddy__buddy_*`; a worker's config has no buddy entry, and with `stdio` it still names `pilot-buddy mcp`. The watchtower has no `pilot-buddy` process of its own.

**The person's own sessions on the endpoint** (PIL1385). A Claude Code session the person starts by hand reaches pilot's tools over the same endpoint with the **person token**, `~person.<HMAC>` (`McpHttp.PersonToken`): signed under `mcp-secret` over text that starts with a NUL, which `NameOf` refuses in a session's name, so no session name (a `/rename` included) can mint it. It says no session, so a call with it goes out for the one whose process sent it (Who is speaking, below). Only the person gets an `Mcp-Session-Id`: each `initialize` makes a connection with its own id, server, subscriptions and folder (a session's token keeps none, as above). A POST or GET carrying an id the node does not know (it restarted) is taken as that connection again, not answered 404, with no roots known and a stream that opens with `notifications/tools/list_changed`; no id at all, or one that is not an id, shares one connection. When the client's `initialize` declares the `roots` capability, the node sends `roots/list` on that connection's stream; the client's answer is a POST of a JSON-RPC response matched by id, and the calls run in the first `file://` root that is a folder on this machine. Before the answer, or with no roots, they run from the person's home folder; `node.log` says once per connection which. At most 256 connections are kept, the oldest first. **Setup:** the `mcp` check of `pilot-node setup` counts the user-level `pilot` entry right when it is `type: http` with the node's URL and `Authorization: Bearer <person token>`, while the node serves the endpoint and `mcp-transport` is `http`; with no endpoint (`--local-only`, port taken) or `mcp-transport stdio` the stdio entry is the right one, and the other kind is "Replace the registration". The fix runs `claude mcp remove` when another entry is there, then `claude mcp add --transport http --scope user pilot <url> --header "Authorization: Bearer <token>"`, and reads `.claude.json` again. No line setup prints and no refusal's by-hand text carries the token: it names `pilot-node setup` as the way. `pilot mcp` over stdio stays for a client that cannot speak HTTP and for another node on the LAN, and the hand-over relay stays for those.

### Reach (#1862)

The watchtower's reach against a dev session's, as three lists, each item a line naming its test in `WatchtowerReachTests` (Pilot.Node.Tests). The same list is posted on #1862.

**As a dev session**
1. File tools in auto permission mode: the stream start has `--permission-mode auto`, no `--disallowedTools`, and a prompt reaches the person over the stream. Test: `Item01_ItReadsAndEditsFilesInAnyPlaneAsADevSessionDoes`.
2. git and gh: no shell tool is disallowed. Correction to the plan's wording: the merge guard (`MergeGuard`) refuses a merge or a push to a default branch only to a session the node started (a plane's, the watchtower's). The person's own checkout is not guarded, so a dev session there merges as the person says. Test: `Item02_GitAndGhRunAndTheMergeGuardRefusesAMergeToANodeStartedSession`.
3. dotnet through `mcp__pilot__run`: `TestGuard` refuses a direct `dotnet test` or build and names `pilot run`, and the rules name the tool. Test: `Item03_DotnetGoesThroughThePilotRunTool`.
4. Issues, flights and a merge at the person's word (the assistant standing) against the lookout on its own, which is refused them. Test: `Item04_AtThePersonsWordItIsTheirAssistantAndOnItsOwnTheLookout`.
5. Any node by the `node` argument, where it is an assistant of that node's and may answer, dismiss and tell. Test: `Item05_AnyNodeByTheNodeArgumentAndThereItMayAnswerAndDismissAsAnAssistant`.

**Closed by this flight**
6. A tool a user-settings deny removed is named with its deny, and never lifted by the node (leg missing-tools). Test: `Item06_AToolAUserDenyRemovedIsNamedWithItsDenyAndNeverLiftedByTheNode`.
7. A repo by name or owner/name (leg outside-repos). Test: `Item07_ARepoIsNamedByItsNameOrOwnerSlashName`.
8. A repo's house rules and dev memory are named in the rules, and its memory folder is writable. Test: `Item08_ARepoHouseRulesAndDevMemoryAreNamedAndItsMemoryFolderIsWritable`.
9. `pilot run` takes the folder the rules name (`--cwd <the plane>`), not the watchtower's. Test: `Item09_PilotRunTakesTheFolderTheRulesNameAndNotTheWatchtowers`.

**The person's, by design**
10. The your-only verbs on the watchtower's own say-so (settings, setup, grants, update, restart), an override (PIL1229), an ask's answer, the autopilot switch and a ring card's dismissal. Test: `Item10_ThePersonOnlyThingsStayRefusedToTheWatchtowerOnItsOwn`.
11. Another node's plane is changed only by that node's watchtower. Held by the watchtower's rules only (no code refuses it). Test: `Item11_AnotherNodesPlaneIsChangedOnlyByThatNodesWatchtower`.

### Standing jobs (#1858)

A standing job is a text the node says to the watchtower every so often, for work that repeats (an hourly sweep) and is not a rule
that outlasts it (an order, above). `pilot schedule <every> <text...>` adds one (`schedule node <every> <text>`) and prints its id
(`sj1`, `sj2`: never reused, even after the job stopped, and never `s1`, which reads as a chat send id); `pilot schedules` lists
those that stand, one line each with the id, the interval, the next run and the text; `pilot schedule stop <id>`
(`schedule-stop node <id>`) stops one for good. The MCP tools follow the command tree (`schedule`, `schedule_stop`, `schedules`).

- **Interval:** 10 minutes to 7 days, as `30m`, `1h` or `1d` (a bare number is minutes). Anything else, an empty text, and a node
  started with `--no-watchtower` are refused, saying why.
- **Where it lives:** `standing-jobs.json` in the node's data folder, written whole to a temp file and moved over on each change,
  and read back on start. Stopped jobs stay in the file, so their ids stay taken. A job or a stop that cannot be written is refused,
  with the error in the node's log. A file that cannot be opened is never written over (it is tried again at the next use), and one that
  is not whole is copied to `standing-jobs.json.unreadable-<time>` before anything is written.
- **When a run is skipped:** a due run compares what the person would care about with what the job's last said run saw: the
  flights not landed with their state, hold and PR as the node holds them, their legs' states and the open cards outside Handled.
  Session rows, ages, token counts and Handled lines are not in it, as they move by themselves. Unchanged, the run is skipped
  (`LastOutcome` reads `skipped: nothing changed`): nothing is said and no tokens are spent. Changed, the job's text is said.
- **How it is said:** through the watchtower's own say path, as its own message in the node's voice, `[standing job sj1, every 1h]
  <text>`, once, and only when the watchtower is not on a turn. Runs due together are said one an idle look, the oldest first, so each
  has a turn, a line in the chat and an outcome of its own. A due run counts as something to say, so it starts or resumes the
  watchtower as an untold card does, but a job alone does not keep the watchtower live between runs. The run is marked said
  (`LastAt`, `LastFingerprint`) only once the say went through; until then it waits (`dueAt` in the file, so a
  restart does not lose it), and a later due run of the same job does not queue a second.
- **The brief's Standing jobs part:** after '## Standing orders' the watchtower's brief lists each live job (id, interval, next run in the
  node's local time), says how to add, list and stop one, that a person's "every hour, sweep" is kept with the `schedule` tool (`pilot schedule 1h <text>`) and
  said back with its id and next run, and the quiet rule. Jobs are not in the brief's fingerprint, as orders are not: adding or
  stopping one never replaces the live watchtower.
- **The quiet marker:** every run's message ends with the rule, and the watchtower ends a run that has nothing for the person with only
  `<nothing-new/>` (`StandingJobs.QuietMarker`; not a `NODE-WORD` brain answer, so `BrainClient` leaves it alone). The transcript reader
  marks the run (`TranscriptEntry.Job`, below), shows a reply that is only the marker as an entry with no words and `Quiet` set, and
  cuts the marker out of a reply that has words, which is shown whole as the report. The stream's `Partial` never holds the marker, nor
  the start of one whose rest has not come yet.
- **How a run's end is recorded:** the stream session's turn end (the one the node already trusts for a turn's end; `TurnTiming.Quiet`
  says the turn's words were only the marker; words beside it are a report) sets the job's `LastOutcome`: `reported`, `nothing new`,
  `no reply` (no words at all), `failed` (an error, or its process went) or `stopped`. A run is `said` from the say until its turn
  ends, and a skipped run reads `skipped: nothing changed`.
- **How a restart keeps the next run:** the next run is counted from the job's own start (`At + k * Every`), so a restart does not
  drift it, and runs missed while the node was down fire once, not once each.
- **Who may use them:** the person, an assistant and the watchtower. A flight's own planner, worker or reviewer and an
  investigator may not.

### The chat (#207)

The conversation with the watchtower is one chat, and the node serves it as one feed (`GET /api/v1/chat?after=<n>`, a
`ChatPage`; `NodeClient.GetChatAsync(after)`; a grant's on the LAN, as a transcript is). A fresh watchtower is a new session
with no history of its own, so the feed is the transcript of every watchtower there has been, oldest first, as one run:

- **Entries** are the transcript page's `TranscriptEntry` (a prompt, the assistant's words, a tool call and its result, an
  error), their `Index` counting across all the watchtowers, so a client asks for what came after the last index it has
  whichever watchtower said it. Without `after` it gives the last 300; later reads give at most 500. Where a fresh watchtower
  began there is a `divider` entry (its text says why: `A fresh watchtower started: its brief changed`, its time the start's).
  A reply's `<ask>` block (below) shows as its question, without its choices.
- **`Working`** is whether the watchtower is on a turn now (the chat's "typing").
- **`PendingQuestion`** and **`Choices`** are the question the watchtower's last reply asked in an `<ask>` block that nothing
  answered, and its choice labels in the order it gave them. The block is the question, then one `- choice` line each, then
  `</ask>`. The watchtower is a background session, whose `AskUserQuestion` blocks until someone answers it in `claude agents`
  (a say is read only between tool calls, so never answers it), so the node starts it with that tool denied and its brief has it
  end its turn on the block instead. The question is answered by the person saying anything, which the node's own `[node]`
  messages and another session's are not, or by a later `<ask>` replacing it, or, when neither has come since the question, by the session's
  next reply in the same turn. A card the node says resumes the watchtower and its reply to the card does not drop the
  question: the buttons stay until the person says something. The person's answer is a say to the watchtower (`tell`), a
  choice's label or their own words, and it resumes the idle session like any say to an idle background session.
- **`Queued`** is what was said to it that it has not taken yet.
- **Notes.** What the node says to the watchtower in its own name (a card it says, a nudge, a wake-up: a `say` whose `Who` is
  `node`) begins `[node] ` (`NodeVoice.Prefix`), and a compaction is its `/compact`; both come back as entries with `Note` set
  (the prefix cut off) so a client shows them dim, apart from the person's words. The closing line a relayed message carries
  is cut off every prompt.
- **Other senders.** What a session says to another (`say`, `tell`, the words of a `compact`) begins `[session <name>] `, and what a program
  says that nobody was seen to start begins `[program <name>] ` (`SessionVoice`), whichever way it goes: relayed, resumed or written to the
  watchtower's stream. It comes back as an entry with the sender in `From` and the mark cut off. Only the person's words come without one, so a
  line that has one is never theirs. The briefs say so to every session, and a design's brief marks its words in the same way.
- **A standing run's mark.** The run's message (a note, `[standing job sj1, every 1h] ...`) and each entry of the turn that answers
  it, up to the next prompt that is not a tool result, carry `TranscriptEntry.Job` (the job id); a reply that is only the quiet
  marker has no words and `Quiet` set, so a client folds the run. Both are optional, so `NodeWire.Version` did not rise.
- **`Schedules`** is the standing jobs that stand (`ChatSchedule`: `Id`, `Every`, `Text`, `NextAt`, `LastAt`, `LastOutcome`), oldest
  first, for a client to show beside the chat with their next runs; null with none, and from an older node.
- **The strip and the folded run (the GUI and the TUI).** With `Schedules` the chat draws a strip between the header and the feed, a row
  a job: its id and interval, its text (one line, ending in an ellipsis with the whole text on hover), its next run and its last run with
  the outcome in this machine's time (the last run is on hover only where the row is too narrow for it), and **Stop**. Every row is one height with its parts on one middle, so a changing word moves nothing;
  with no jobs nothing is drawn and no room is kept. Stop sends `schedule-stop node <id>` as the person; the row stays with its button
  reading Stopping until the node's next page no longer carries the job, and a refusal is said in the chat in red as a refused message is.
  A standing run (the entries carrying `Job`) is folded into one dim line, `sj1 every 1h, ran 08:37, nothing new`, with its tool calls
  counted and folded under it (a click on the line shows them): a quiet run shows nothing else, a run that reported shows the line and
  then the report as an ordinary reply, and a run still working says it is running, whatever it has said so far.

- **The model switch and the meter (PIL1859).** Under the box the chat page shows two accent Segmented bars, the watchtower's
  model (Sonnet, Opus) and its effort (low, medium, high, xhigh), and one meter line. All of it reads the node's page:
  `WatchtowerSetting` is the chosen pair (never the click) and `WatchtowerChoices` the pairs offered, so the bars show only
  from a node that has the `watchtower-model` verb. A press sends `watchtower-model <pair>` (`pilot chat model <pair>`),
  the pressed segment shows working and neither bar takes a press until that node answers, and a refusal is said under the bars; both are kept per node,
  so another node's watchtower shows neither; the chosen segment changes
  only from the node's next page. When the page's `SwitchWaits` says the running model is not the pair yet, one dim line
  (a row kept for it, so nothing moves) says `Switches to Opus at high · its turn ends first`, or the start gate's words.
  The meter is a thin bar of context used over the window and, beside it, `context 118k of 200k (59%) · compacts at 60% when
  idle · spend 4.2M over 2 d`, in the Sessions page's figures. At or past the compact share the bar takes the warning colour
  and the words say `near full`, so colour never says it alone. It wraps to a second row where narrow, and in pilot-tui it is
  text that wraps to at most three rows. On hover it also says the other rule: the watchtower is compacted after `watchtower-compact-idle`
  minutes idle with more than `watchtower-compact-above` of context. With no session on the page (an older node, a snapshot file) neither shows; with no switch command only the
  meter does; a design's chat (`Embedded`) shows neither.

Which watchtowers there have been is kept in `watchtower-sessions` in the node's data folder: a line each (the row it ran as,
its latest Claude session id, when it began, why), written when the node starts one and kept current as the row's session id
moves (a say resumes a session under a new id, whose transcript holds the earlier history). Rows of the watchtower's name the
node has seen are folded in, so one an older node started is in the chat too. After a restart, or once the rows are archived,
the earlier conversations stay readable. A watchtower that never said anything has no transcript and no divider.

The brief makes the watchtower the person's assistant in the window as well as the fleet's lookout: it answers in plain
words, asks with an `<ask>` block when a choice is the person's, tells the node's `[node]` messages and other sessions' from theirs, and
carries out "let's launch a flight for X" as `pilot issue create`, then `pilot flight create`, then `pilot flight plan` (the
planner's own overlap check covers "already flying"), saying back what it made with links. "Plan a leg on <code>: …" is
`pilot leg plan` then `pilot flight planned`, so the plan card comes back. What is the person's alone (merge, land, the
settings, grants, updates) it asks for as its command, which the node turns into the Allow card (see **Who may do what**),
and never does silently.

### Compaction

Claude Code's prompt cache lives an hour, and a session woken after that reads its whole context again at full price.
The node's compactor is a heartbeat over the background sessions it will wake again: the watchtower while it has
something to watch, and any session waiting on a job of its own (a worker that handed a suite over with `pilot run`,
idle until the job wakes it). Each one idle 50 min with more than 100k of context is compacted while its cache is
still warm, and one past its share of the window (`watchtower-compact-share`, 60 by default) as soon as it is idle: `compact session/<id>`, which resumes it with Claude
Code's `/compact` as its next turn, its focus what the summary keeps (for a worker, its task and the job it waits on).
Below 100k a cold read costs little more than the summary, and a fresh session starts near 50k anyway. A session is
compacted once per stretch of idleness, not again until it has answered something, and is left to settle for 5 min after a compaction or a replacement (a compaction is itself an answer, and its reading is the old size until a fresh turn; SE1, 2026-11-10, was compacted and replaced every 30 s for four minutes on that old reading). A worker compacted for being past its share and still past it once settled is said once on a Handled line and not compacted for its size again until it reads under its share; one mid-turn is refused, never sent
`/compact` as words, and an interactive session is never touched. Each compaction is a Handled line, and one refused
is tried again in 10 min. Five refusals in a row for one reason, over at least two sessions and with none going through between them, raise one For-you card (`compactions-refused`), which the next compaction that goes through closes. This replaced the watchtower's keep-warm round every 50 min: finding stalls is the leg watch's.
`pilot compact <session> [focus…]` does it by hand.

### Signals

- **What reaches your phone** is decided by the node, by card kind, in one table (`PhonePush` in Pilot.Contracts, beside
  `ToastTier`), and told to the watchtower: a card it says has brackets that end in `push` (`[ring, leg-failed, push]`) when the watchtower
  is to push it, and the watchtower pushes exactly those with Claude Code's push notification. The node keeps per card that it was marked
  (`watchtower-told` in the data folder), so each is pushed once: a fresh watchtower's brief carries the mark on the cards it
  lists, a card told before it rang, in a wake, or with no room in the brief is said again, marked, once its push is due, and a restart
  marks none twice.
  - *Pushed as soon as the card rings:* a question for you (from For you too: `assistant-ask`, `session-waiting`, `worker-waiting`,
    `pair-asked`, `pair-code`), a session's held question or permission prompt once its card rings (`session-ask`, never from
    For you), a ring raised by hand, and a failure only you
    can decide (`leg-failed`, `conflict-decision`, `go-around-cap`, the review loop and its caps, a refusal, work that would be
    lost, your machine or money).
  - *A ring the watchtower raises*, new or on an existing card (`ring card/<id>`), is answered with the word to push it, once per card. While the
    brain or an investigator still decides whether it rings, the answer says not to push yet, and the card is said marked if it rings. A ring
    somebody else raises (a flight's session, `pilot ring`) is said to the watchtower, marked.
  - *Pushed only if still open at its retell (30 minutes on):* a ring the watchtower may settle first, such as `overlap` and
    the stalls, failures and checks it can answer with a nudge, a go-around, a resume or a re-run.
  - *Never pushed:* Handled lines, For-you cards (the digest, a release that is out, a ring the brain judged quiet) and whatever the node or the watchtower settles itself.
  - A watchtower that asks you a question itself (AskUserQuestion) pushes one short line first, since it cannot push while it
    waits for the answer; its ask card (`watchtower-ask`) is never said to it. A permission prompt comes with no push from the watchtower:
    its card is on the desktop and in the chat, and rings there after 15 minutes.
  - *A push Claude Code did not send* is not lost: the node reads each PushNotification result on the watchtower's stream, and
    when Claude Code says it was not sent ("Mobile push not sent (Remote Control inactive).", "Not sent: this terminal is
    active ...") it raises one For-you card (`push-unsent`) per reason and fresh watchtower, naming Claude Code's words and the
    push's message; a repeat updates it, and a push that goes through closes it. Once closed, the same reason raises no second card until a
    fresh watchtower starts; the node's log has every refusal. The watchtower is not told of it.
- **The digest**, at 08:00 and 18:00 local time (`pilot digest` for one now): a For-you card of what landed, what the
  node and the watchtower handled, line by line, and what is parked (held flights, failed legs, open cards). Each one is
  raised, whatever was dismissed before, and covers everything since the last digest, also after a restart (12 hours with
  none before it). A newer digest closes the last. It needs nothing of you, so it is not pushed.
- **Budgets** are applied by the node: a worker past its leg's budget rings with **Extend** (by half) and **Redo leg**,
  and keeps working until you choose. `pilot leg extend <tokens>` raises it by hand.

### Usage

The node reads the account's 5-hour and 7-day usage once a minute from `rate-limits.json` in the Claude config folder,
which the controller's status line writes from the `rate_limits` Claude Code hands it, and **whose** it is from Claude
Code's `.claude.json` (its `oauthAccount`: email, display name, organisation and plan; inside `CLAUDE_CONFIG_DIR`
when that is set, else in the home folder). No token is read and no API called. The account rides on the usage row, so
it shows even where no status line writes figures, and a login changed to another account starts its figures over
rather than merging them. `pilot status`, the Sessions header (`ada@example.org (Example, team) · usage …`) and the
`?` card say it, so on a fleet of machines on different accounts it is plain whose node, sessions and usage these are. Every open session's status line writes that file from its own last response, so the node keeps only the newest
figures per window: a later reset is a new window, an earlier one is a stale writer and is ignored, and within one
window the higher share wins (v1's figures flipped between whoever repainted last). A window's reset is kept to the nearest whole minute by both readers (the server's `resets_at` jitters by up to a second on every read, which re-raised the start gate's hold card and moved the hold's until each time, and made the status line's whole-second stand-in read as an older window than the server's). `pilot status` and the GUI's
header show it (`5h 42% (resets 14:00) · 7d 64% (resets Sat 10:00)`, with its age once it is old); past 90% of the
5-hour window a For-you card says workers will stop, once per window.

**The window holds every start the node makes by itself.** One gate (`StartGate`) serves a leg's start (the sweep's, after
a leg is done), a planner (`flight plan`), a reviewer (the PR's, a rebase's, a go-around's fresh one), the watchtower the
node keeps, and a compaction's resume (`compact`, sent by the compactor). The one exception is a watchtower that ran a moment
before and ended unasked, which only a limit really reached or a reboot request holds (see The watchtower, #2301). While the 5-hour window is at or over the
`start-limit` (90 % unless set), the start waits and one Handled card says what waits and until when
(`TIA1 waits to start its reviewer: the 5-hour window is 95 % spent (the limit is 90 %); it goes on after 14:00`), once
per window however often the sweep looks. The gate also holds when the window, at the rate of its last 15 minutes, is
heading past the limit before its reset (`the 5-hour window is 92 % spent and heading for 100 % before 23:20 at 1.0 % a
minute (the limit is 98 %); it goes on when the pace drops, or after 23:20`), so a fast burn early in a window holds
starts too, and the hold lifts by itself at the next ask once the pace falls (#1416). From 2.5 h into the window until
its last hour, a burst holds only if the window's own average since it began (its percent over the minutes gone) heads
past the limit too, and the held line says both (`... at 0.5 % a minute, and 0.4 % a minute on average since 06:10 ...`):
a short burst in a window under an even pace holds nothing there. The average never holds by itself, and the first 2.5 h
and the last hour keep the recent rate alone. The rate needs two readings of the
same window at least 5 minutes apart that rose by at least 2 points (the figure moves in whole percents, so one step is
no pace). The readings are kept in `five-hour-readings.json` in the data folder and read back on start (rows older than
30 minutes, of a passed window or of another account dropped), so a restart keeps the pace (#1459); a node with no file
holds only on the current figure until it has 5 minutes of readings. A node just started with no pace yet (its readings older than 30 minutes, or none) holds every start while the window is within 25 points of the limit, until it has 5 minutes of readings and at most 10 minutes after it started (#1459). A verb held on the pace answers `held, at the latest until 23:20:` rather than `held until`, and so do the hold line of `pilot status` and the design chat status, and the card is
raised again when a hold on the pace becomes a hold at the limit in the same window. The node's sweep (every minute; the watchtower's and compactor's looks too)
takes the start once the window has reset, with no one asking again. A flight of a repo in `priority-repos` uses
`priority-start-limit` (98 % unless set) for all of these, a session of no flight (the watchtower) the plain limit. The
limits are read at each start, so a saved setting counts at once, with no restart.

`five-hour-pace` (on unless set) is the switch for the pace. Set off, the gate holds a start only once the window is spent to
the limit: neither the projection of its last 15 minutes nor the blind hold of a node just started holds one, and `pilot status`
shows no hold until then. The window can then run out before its reset, so it is for a person who would rather spend it than
wait: on 2026-12-21 a 15-minute burst at 10 % of a fresh window projected 118 % and held every start on DE1 for hours. Like
the limits, it is read at each check and counts at once.

- **No figures, or ones older than 30 minutes, hold nothing:** a node that cannot see the window starts as before. So
  does a window whose reset has passed.
- **A held reviewer keeps no review.** The PR is open and its review is none, so no old pass lets the merge by a head
  nobody read (a rebase or a go-around's fix is a new head); the sweep starts a review for such a flight by itself.
- **A person's own say is theirs:** `leg start`, `restart-watchtower` (its card's button) and `compact` typed by hand
  go ahead over a spent window. A `leg start` from the node or from a session the node started (the watchtower, an
  investigator, a flight's planner, worker, reviewer or validator), a card's Start the watchtower presses included, is held
  like the sweep's and refused with the gate's words (`anyway` gets no node session past it), the card staying open for the
  person (#1505); the watchtower's answer at the person's word in its chat is the person's. The held card says the node
  takes the step by itself once the hold lifts and that there is nothing to press. `flight plan` and `flight review` by
  hand are held like the node's own (the command
  succeeds, the card says it waits). A held planner is kept in memory, so a node restarted while it waits asks again
  (`flight plan`).
- **A flight shows the tokens it has spent so far.** The node sums the spend ledger per flight (every session of it, since its
  first message) and puts the figure on each flight of the snapshot it sends (`FlightRow.Tokens`, null with no spend; only the
  snapshot carries it, never the row the node keeps, so a spend makes no change event, and a client keeps the last figure it was
  told across a changed row). `pilot status` prints it on the flight's line (`1,234,567 tokens so far`) and the Flights page
  under the Sessions cell of its row (the same words, nothing shown with no spend), beside the spend block of the flight's own
  page. Home names the 3 flights that spent the most **today**, largest first, with their tokens and the window they are over
  (`Most tokens spent, today, 2026-10-18 00:00 to 09:41 UTC`), from the same `today` report the Spend page reads; the ledger's
  no-flight row is no flight, and no line shows when nothing was spent today. The GUI reads that report again once 30 s old
  while Home is the page shown.
- **The 7-day window rings and never holds:** at or past `week-limit` (90 % unless set), the first start of each 7-day
  window raises a Ring card (`usage-week`, closed when the next window's opens), and the start goes ahead; only the
  5-hour window decides whether a start waits.

## The LAN

`pilot-node --lan` (port 47731, `--lan-port` for another) listens on the LAN beside its socket and announces itself
with LAN.Lib's beacon as `pilot-node`. **To see a node and to command it another machine needs a grant.** Whoever reaches the
port without one is told which node this is and how the two are paired, which the beacon says anyway, and nothing of
what goes on here (`NodeLan.OpenInfo`, `NodeInfo.Unpaired`): no sessions, no events, no repos. A command from the LAN goes out
under the name of the machine it comes from (`SE2/gui`), so it passes for nobody here, the watchtower least. Hooks and the list of
grants stay this machine's, and so does answering or revoking a grant. A grant is given by **pairing** the two machines and in no other way,
over SSH too, and after that all they say to each other is encrypted (below).

With `--node`, the reads of a paired machine answer for that node, and what they print names it where it would otherwise read as this
machine's (#2023). `pilot spend`, `decisions`, `settings` and `job <id>` print the named node's own. The commands `job <id>` prints
to copy, and the one `strays` (and the strays line of `status`) gives to end a process, carry `--node <name>`, since the same id on
this machine is something else. `grants` says to run it on that node, and `grants revoke`, `settings set` and `settings setup` are
refused there with the same advice (`settings set maintenance` excepted). A node too old to open one of these reads is an error that
names it, its version and `pilot update --node <name>`; this machine never answers in its place.
No command takes `--node` and ignores it. `pilot connect`, `nodes`, `nodes add`, `nodes remove` and `gui overlaps` are about
this machine only: a `--node` naming another machine is refused, saying to run the command there, before anything is done
(looking up a name it does not know may listen on the LAN). `PILOT_NODE` does not stop them, so they run here with it set.
`node label` and `node taint` name their node first, and a `--node` naming another one is refused.
**Taking a grant back ends what that machine is reading at once** (`NodeLan.EndGrantAsync`), an event stream it has open too.

**A card's button gives another machine no more than the command behind it.** The person there answers this node's cards from their window,
but for a button that runs what stays this machine's (`Standing.IsForThisMachineOnly`): who may command it, its setup, and every setting but
maintenance. So **Trust** a folder, **Lower the disk alert**, the first run of the idle disk sweep and **Turn toasts off** are pressed here. The refusal names this
machine, and the card stays open.

**An assistant on another machine is an assistant here** (Who may do what, below). It is refused what one here is refused, in the same words, and
what it does of the person's leaves the same Handled line. The other machine says that it is one.

**lan-loopback** (setting, or `pilot-node --lan --lan-loopback`; off by default, shown only while `lan` is on) makes the node
listen on `lan-port` on this machine's loopback only (127.0.0.1 and ::1, never every address) and announce nothing: no
beacon, no firewall rule, and `pilot-node setup` makes none. It is for a node reached over SSH, as on a cloud VM, so
only who can log in to the machine reaches its port at all. What comes over the forward still arrives on loopback TCP, which
the node treats as remote, so it still needs a grant: others who log in to that machine reach the port as well. It is the far side of
`pilot nodes add --ssh` (below). A change takes the restart `lan-port` takes.

**A route is closed unless it is mapped on what opens it** (`OpenRoutes.OpenTo`): one that is mapped on the app itself is this
machine's alone, over the node's socket. It is the route that will answer which decides, so however its path is written, the answer is
the same. Four are open to anybody: which node this is, an ask for a grant, its ticket, and the asker's key. The others take a grant,
but for the one the machines of a fleet talk over (below), which one that was taken out may ask too, once it has proved its key. The
whole list is in `OpenRoutesTests`, and a route comes on it only by hand.

**A machine that is not let in can use up little.** No more than 4 KB of a body is read from it: a route that is open to it refuses a
longer one before it is read, and when the request itself is refused, a longer one is not read on either, and the connection ends. The
connections of all who are not let in yet share 256 places (`LanPlaces`). When these are taken, the newest gets one all the same, and
the address that has the most gives up its oldest. An IPv6 network (a /64) counts as one address here, and in the one that has the most
it is again the address with the most. So whoever opens one connection after another, from one address or from a network of its own,
uses up its own, and a paired machine gets in meanwhile. Once it was let in, its connections take no place. A connection that says
nothing is closed after half a minute, and an encrypted one has ten seconds to start.

### Pairing two machines

`pilot connect <host>:47731`, and **Pair** on a node's Fleet row, pair this machine with that node. It works
over any network that reaches the node's port.

1. The two machines show each other their keys, and each works out the same two codes from them, of six digits each.
2. **This machine shows the first one:** `Pairing with SE1: type 123 456 there`.
3. **On SE1** a card says `DE1 wants to pair with this machine`, and no more. **Open** leads to the pairing's window, where a person types that code. SE1 compares
   it with its own, and only when it is right does it show the second one.
4. **That one is typed on this machine**, in the pairing's window here or at the terminal `pilot connect` runs in, and this machine compares it. Then the two are paired.

**The machines compare, and nobody has to.** With somebody between the two, each has a pairing with them and none with the other, so the codes differ and the first one
that is typed is wrong. After three wrong ones the pairing is over, and it is over after five minutes too. No click pairs anything: on a card, Open leads to the window and Dismiss is a no.
**Nothing is let in before both codes were typed:** this machine says that they were, over the encrypted connection (`POST /api/v1/pair-back`), and a pairing that ends earlier leaves nothing behind.

At SE1's own terminal, or in a login there over ssh, `pilot connect --code 123456` types the code, and prints the one to type here.

From then on commands, chats, transcripts, files and the event stream go between the two encrypted, on the port the node has
always used. This user's windows, command line and node share one pairing. The nodes do the pairing themselves (`NodeLan.Asking.cs`, `NodeLan.Pairing.cs`), so one runs on each machine.

**One pairing goes both ways.** When the nodes of both machines are on the network, each may command the other from then on, as both
windows say, and `pilot connect` ends with `paired both ways`. It goes one way only, and says
why, when this machine's node is not on the network or the other one is reached over SSH.

**A machine has one name** (`MachinePrefixes`): two letters and a number of up to three digits, such as `DE1`. It is the first two letters of the
computer's own name and 1, or what `pilot settings set machine` says. Cards, lists, `--node` and what comes from a machine have that name, and nothing
else that a machine says of itself stands beside a pairing's code. A name says where to look, never who it is.

- **What has not the form of a name is not taken for one:** an ask that says anything else rings no card, and `pilot connect` pairs with no node that gives
  another.
- **Until both codes are right, nothing else that the other machine writes is shown.** Any machine may be what answers at an address, and a person does what pilot
  says while they pair. So every sentence is this machine's own: why the other one does not go on is said by the status it answers with (`NodeLan.NotBegun`, `NotShown`),
  and why no answer came by its kind (`NodeClient.WhyNot`), as an exception may quote what did come. What a node says of itself is its name, the computer's own when it
  has fewer digits than a code, and how it is paired with (`NodeClient.OpenPart`). No more than 64 KB of an answer are read, and none is waited for longer than 30 seconds.
- **Two machines of one name are not paired.** Give one of them another first. When it is the same machine set up anew, see below.
- **A node is called here what it is held under,** whatever it says of itself (`NodeClient.GetNodeAsync`): the name was given when a person paired it, and its key
  proves that it is that machine. Which node is this machine's own that one says itself, and no announcement on the network.
- **A paired node is found by its key, wherever it is** (`Whereabouts`, `PairedSearch`). Anybody on the network can announce any name at any address, so an address
  says where to look and never who is there. A connection tries the address at which the node was proved last, and its SSH forward when it has one. Half a second
  later, or once those have failed, it tries beside them what is announced under the node's name or its computer's. The first at which the node proves its key is
  taken, and kept as the address it was proved at last. Where it was before stays on record beside that (`HeldGrant.Before`) and is tried at the same time, until the
  node answers there again or a person pairs with it anew: what was announced can be a machine that passes on what goes to the node, and may stop doing so.
  An address is the one machine's that was proved there last, so it goes from the record of any other.
  Eight are tried at most, those on record always among them, and when more are announced chance says which.
  An announcement that is not the node's costs one attempt and changes nothing else: the others do not wait for it, and a node that is away is said to be not
  reached, whoever has its name. The node's calls to the others, their event streams, `--node`, `pilot mcp` and the windows all find a node so. One that is given by
  its address alone is asked for there and nowhere else, but for a window, which asks it its name as it starts and goes by that.
- **An address is a host and a port from 1 to 65535** (`NodeClient.IsAddress`). What is none is dropped where it comes in, be it from a file, from another machine
  or typed. A paired node with no address on record is looked for where it is announced.

- **Only the person at a machine types a code there.** An assistant may ask for a pairing, and cannot end it well, nor can the watchtower at the person's word
  (`NodeLan.CodesAreThePersons`): neither sees the other screen. The code that is waited for is on no card and in no answer, as every program here can read those. A no is taken from either.
- **One ask is taken at a time.** One whose machine shows no key ends after 20 seconds. When another machine is turned away meanwhile, a Handled line says so and whose
  ask stands in its way, so whoever sits here can refuse that one, or start the pairing from this side.
- **Each card shows on its own machine only** (`CardRow.ThisMachineOnly`). A window lists the cards of every node it is paired with, and would show
  the two of one pairing side by side. So the node sends no other machine such a card, nor what was answered on it or a line about it, and takes no
  command on it from there (an answer, a `tell`, a `ring`), whatever else that machine may command. Nor does it say anything of it where other
  machines read along: not in the digest, not in the fleet summary, its records and what has gone stale (`NodeState.CardsForAll`), and not to its
  watchtower, whose chat they show, so the card has no **Chat about this**. A session on this machine that lists the cards sees it, and what
  that one says of it, in its chat or its transcript, is not held back.
- **A paired node is never talked to in the clear.** When what answers at its address does not prove that it is that node (it
  was set up anew, an older pilot was put on it, or another machine has its address), nothing is sent to it. The command says so and
  how to pair again, and the Fleet row offers **Pair again**. That holds for a node given by name (`--node SE1`) and found at a new
  address too: the name travels with the address, as `SE1@host:port`. So does a paired node given by its host's name
  (`--node DESKTOP-…`), which the pairing keeps, and a window (`pilot-gui`, `pilot-tui`, `pilot-buddy`) given only a `host:port`
  asks the node its name as it starts. A bare `host:port` that is not a paired node's last address is taken for what answers there
  says it is, and for a window that starts while nothing answers it stays unknown, so give the node's name. A node that was set up
  anew and is somewhere else as well is paired again there: `pilot nodes` lists that address under its name, and what a command for
  it says names it too.
- **Nothing that is sent lets a machine in.** It proves its key on every connection, and what a request says of itself counts for nothing
  (`NodeLan.VerifyAsync`). What an older pilot has left of the tokens there were before ends as the node starts, both those it gave
  (`grants.json`) and those this user held (`client-grants.json`). For each there is one Handled line, `VM1 and this machine have to be
  paired now`, which says where to do that (`pair-again`).
- **To a node that nothing is held for goes only the pairing** (`NodeWire.IsOfPairing`): the question who it is, and the ask. A command, a chat or a file is not
  sent, as anybody on the way could read it and anybody can answer to a name. The command says so and how to pair.
- **A node with an older pilot cannot be paired with,** and `pilot connect` says so: update it there first. An older pilot that asks this
  node is refused, and told the same.
- **Before they are paired the windows show the node as a row to pair from, and nothing else of it** (the Fleet page, below). Nor is it
  asked anything: a window opens no connection to a node that nothing is held for.
- **A node with an older pilot tells everybody what goes on there,** until it is updated: that is on its side.
- **A window opened with `--node` before the two were paired** shows only that they are not: open it again.
- A machine gives out codes for five pairings and then for one a minute, so nobody between two machines can try until two
  codes match. Asking and being asked are counted apart: what this node asked for is kept in `pairing-codes.txt` in the data
  folder, and what it was asked for is counted while it runs. A pairing that goes one way ends with `pilot grants revoke` on the node,
  or with **Forget** on this machine. For one both ways, see below.

The encryption is LAN.Lib's
([docs/paired-encryption.md](https://github.com/SharpAstro/LAN.Lib/blob/main/docs/paired-encryption.md)): P-384 keys and
AES-256-GCM, both .NET's own, with fresh keys for every connection, so a machine's key stolen later opens nothing recorded
earlier. That key is made at the first pairing and lives in Windows' Credential Manager (`pilot/device-key`), elsewhere in a file
only the user can read. It is never replaced by itself, as every pairing rests on it: when it is gone, pilot says so and what to do.
HTTP and web sockets run inside the connection as they are (`SealedConnection`, `SealedStream`, `SealedLan`). The node tells
an encrypted connection from plain HTTP by its first byte.

### One pairing for the whole fleet

Machines that are paired both ways are one **fleet**. A new machine is paired once, with any one of them, and is in with all of them, so
four machines take three pairings (`NodeLan.Fleet.cs`).

- **What a pairing lets in is in its window:** it names the machines of the fleet. Each may run any command on the new one, and the new one on
  each. No machine gets more by that than it could have had before: of two that command each other, either could let a third in on both.
- **The others hear of it from the one it was paired with,** over the encrypted connection the two have (`POST /api/v1/fleet`), at once,
  and with the next round (one a minute) when they were off or away. A Handled line says it on each: `LE1 joined the fleet, paired on
  SE1`. In `pilot grants` such a machine is `in the fleet, paired on SE1`.
- **Taken out on one, it is out on all.** `pilot grants revoke` or **Forget** on any machine of the fleet does it. The answer says which of the others know, and one
  card names those that do not, until each of them does (`DE2 and LE1 have not heard yet that SE1 is out of the fleet`), as SE1 may command them for so long. The
  machine itself is told when it next asks, within a minute, and lets go of the whole fleet. To take *this* machine out, do it on another one.
- **Whoever it brought in goes with it.** A machine that is in the fleet through SE1 alone is out when SE1 is, and does not come back with it. `pilot grants`, the
  Settings page and the window of a pairing that takes SE1's place name them before, and the answer names them after. What is still yours is paired again.
- **What it had this machine go on with ends too:** the jobs it had asked for, kept ones among them, and its schedules (`WorkOfMachines`). A Handled line names them.
- **A machine that is paired one way,** or reached over SSH, is in no fleet: it is told nothing, and what it says is not read.
- **The machines of a fleet share what they read from GitHub** (the open PRs, the issues, the Ideas), so one of them reads a repo and the others take it.
  A shared list saves the reading and decides nothing: before a node starts, stops or merges anything because of a label or a state in one, it reads
  that one PR or issue itself. No list is taken from a machine outside the fleet, and what one that is only commanded from here says of its own flights
  starts nothing here and holds nothing up: no flight, no review and no ring waits for it. What GitHub says does count: a follow-up whose issue has the label of
  such a machine rings three days later than others.
- **They keep one count** of the Opus sessions, with one cap and one flight per repo where that is set, and of the CI jobs, on the machine with the lowest name
  that answers. A machine outside the fleet keeps no count and is asked for no slot, what it says of a cap is not taken, and when it asks itself it is refused. A flight
  is taken over from a machine of the fleet too, and from no other (**Handing a flight to another node**).
- **A machine that was set up anew has a new key,** so it is paired again; under the same name it takes the place of the one before, which is taken
  out of the fleet, and which commands this machine no more when it was paired one way. It may also be a second machine of that name, so whoever pairs the two is told this before they type, in the window of either and at
  the terminal. Then the pairing is stopped, and one of the two is given another name first.
- **A name is one machine's.** A machine that was given another name (`pilot settings set machine`) says so to each of the others itself, and is called that there
  from then on, with a line: `SE1 is called SE2 now`. What one machine says of the name of another that is known already is not taken. Nor is a name that another machine
  has: that one goes by its old name there, the person is told, and `pilot settings set machine` refuses it to begin with. One that joins under a name that is another's
  is not let in there until it has one of its own, and a line says so.

**Who is in the fleet no machine says.** Each works it out (`FleetRoll`) from two things that persons did:

- **Who was paired with whom.** Of that each machine says its own, over the connection that proves which one it is, and nobody says another's.
- **Who was taken out.** That any machine of the fleet may say, and each passes it on with the machines it came by.

**No clock decides which of the two came first.** Each removal has an id, made where a person did it, and a pairing says which removals were known where it was made. One that
it knew of does not end it, whoever brings that up again and whenever: a machine that was off for a week, say. One that it did not know of does. So when a machine was taken out
on DE1 and paired again on SE1 before SE1 had heard of that, it is out again, a line on SE1 says that it was taken out on DE1, and it is paired once more. Only a removal from a week before the
pairing and more ends nothing. One that is out is kept as out for good, so no pairing from before brings it back.

The fleet is whoever is reached from this machine over pairings that count. That settles the rest:

- **A machine that is out is not heard,** but for one thing: that the one it went by is out as well. Of two that take each other out nobody else can know which one is
  still its person's, so both are out then, and the person pairs the right one again.
- **This machine lets go of the fleet when one of its machines says that it is out,** but not when that came by one that is not in the fleet here. Then a line says who has it so.
- **A removal goes to all who were in the fleet, and to those that went from it lately by another machine's word:** the one that is out may have cut them off.
  A line about a removal says where it was done. When nobody did it there, that machine is somebody else's now: take it out as well. One that is out itself is waited for as long as
  it is looked for, a month, or until a machine is paired under its name.

Each node keeps this in `<data>/fleet.json` (`FleetBook`), and what it grants and holds follows it. The file from before is taken over once: the machines that were in the fleet are
then paired with this one, and those that were out are out. The machines of a fleet hear each other once both have this version (wire 51).

### Nodes over SSH

A node on a machine that is not on the LAN, such as a cloud VM, is reached through an SSH port forward.

1. **On the far machine** (the VM), `pilot settings set lan on` and `pilot settings set lan-loopback on`, then restart its node.
   It then serves on its own loopback only and announces nothing.
2. **On this machine**, `pilot nodes add VM1 --ssh me@vm`. `me@vm` is what `ssh` is given: `user@host`, or a host alias of your
   own ssh config. The name is the machine name the far node reports; a different one is refused.
3. **What this machine's node then keeps** (entries live in `<data>/ssh-nodes.json`, which `nodes add` and `nodes remove` edit):
   an `ssh -N -L` from a loopback port here to the far node's loopback port, with `BatchMode=yes`, `ExitOnForwardFailure=yes` and
   a keep-alive. When ssh exits the node starts it again after a growing back-off, which starts over once a tunnel has stayed up
   for a while; when the machine wakes from sleep it ends and restarts every tunnel at once, as the old connection is dead
   even when ssh has not noticed; and it probes the far node through the forward, so a tunnel that is up but has no node at the
   far end says so. Each tunnel's state, since when and last error is on the node's row (`NodeRow.Tunnels`) and in `pilot nodes`.
4. **Pair the two.** `nodes add` then pairs this machine with that node through the forward, by the codes of any pairing (above), and one
   way. Nobody need be in front of the far machine: the command says how to type this machine's code there, `pilot connect --code 123456`
   in a login (`ssh me@vm`). A code is the person's to type, and what is sent along with `ssh` is not seen to be theirs (Who is speaking, below).
   What that prints is the code to type here. The two commands are made to be copied, so they have the target you gave and the code that this
   machine worked out, and nothing that the far node says; its answers stand under its name, as `VM1 says: …`. A node this machine is paired with already keeps its pairing, over the forward too, and is not asked. Later on, **Pair** on
   its Fleet row or `pilot connect 127.0.0.1:<port>`, with the forward's port, pairs the two, and says the line as well.

**What is said to such a node is encrypted from pilot to pilot, inside SSH,** and it proves its key on every connection, also when this
machine's node looks whether it is there. SSH does not say who has the port at either end of a forward: it is any program that takes it
while the tunnel or the far node is down. Such a one is told nothing and is not taken for the node. The tunnel then reads `no node at the
far end`, with what answered there, and is left up, as the two can be paired anew through it. While nothing has the port over there, ssh
takes a connection all the same and ends it: that node is away, and a command waits for it as for any other.

`ssh` itself is yours: it needs a **key or an agent** (BatchMode asks no password), and the **host key accepted once by hand**
(run `ssh me@vm` once). A failure says ssh's own line with what to do for a known one.

Seeing it: the Fleet page of the GUI and the TUI has such a node as it has a LAN node, before it is paired as a row to pair from. Its
row says `ssh me@vm` where a LAN node says `host:port`, with the forward (`127.0.0.1:<port>`) on hover. While this machine's node
says the tunnel is not up, the node shows unreachable with the tunnel's words in its status line, `tunnel down since 10:12: <ssh's
error>` or `no node at the far end since 10:12`, a long error ending in an ellipsis with the whole on hover; it reads live again
once the tunnel is back. An up tunnel adds no words.

The far node does **not** see this machine as a peer: there is no reverse tunnel, so a node over SSH is seen and commanded
from here and never the other way round. It is in no fleet, so each of the two counts its own sessions against its own cap.

**WSL2:** LAN discovery does not cross WSL2's default NAT networking. A node running inside WSL2 is not seen by
`pilot nodes` from Windows or the LAN, because the beacon does not leave the WSL2 virtual network. Reach such a node by
its address instead: the WSL2 address (`ip addr` inside WSL2, usually `172.x.x.x`), as `pilot connect <wsl-ip>:47731`
and `pilot --node <wsl-ip>:47731`. WSL mirrored networking (`networkingMode=mirrored` in `.wslconfig`) may carry the
beacon too; the address route works either way.

```bash
pilot nodes                                    # the nodes announcing themselves on the LAN, by host:port; a paired one where it was proved, or that it was not reached
pilot connect 192.168.1.20:47731               # pairs this machine with that node: each shows a code to type on the other
pilot connect --code 123456                    # on the machine that was asked: types the code the other one shows
pilot --node 192.168.1.20:47731 status         # a command against that node (or PILOT_NODE=...); connect and nodes stay here
pilot-gui --node 192.168.1.20:47731            # the whole window, its buttons and chat, on that node
pilot grants / pilot grants revoke <id>        # on the node: which machines may command it, and taking that back
```

An ask lives while its asker keeps reading its ticket (LAN.Lib's `LanInvites`: one at a time, gone when the asker
goes). What it brought lives in this user's `<data>/client-grants.json`, under the node's name (for a pairing both ways in that of the
node's own user too), with the address it was proved at last: the key the node proved, which is no secret. The node keeps the asker's key
(`LanGrants`).

### Another machine in the fleet

Each machine runs its own node, on its own person's Claude account: a node is the one writer of its machine's
sessions, flights and jobs, and never speaks for another. To bring a second machine (a desktop beside a laptop) in:

1. **Install a release** there as above (`gh auth login` first: the releases are the private repo's, and so is the
   self-update).
2. **`pilot-node setup`** (with `--repo-root <org root>`, and `--machine SE2` where the machine name's first two letters
   would clash with another machine's prefix). It saves the LAN on (and what was given) in the node's settings file,
   installs the hooks, installs the logon entry and starts the node, and asks Windows for elevation once (it prints the
   script first) to allow the node's ports by port, with no program: UDP on the discovery port (rule `pilot2 LAN
   discovery`) and TCP on the LAN port (rule `pilot2 node`), Private and Domain profiles only, so every pilot-node,
   pilot-gui and pilot build at any path listens with no firewall dialog. The earlier per-program `pilot-node` rules are
   deleted. A local-only node, or one with the LAN off, makes none. Changing `lan-port` leaves the TCP rule out of date
   until the next `pilot-node setup` (or the Settings page's Firewall fix). An optional "Old firewall rules" check counts
   the per-path inbound allow rules of programs that no longer exist (worktree builds, under the repo roots, scratch and
   temp folders); `pilot-node setup` only says how many, and its `Remove (asks for elevation)` fix deletes exactly those
   rules (inbound, by program path) with one elevated script. `pilot-node setup --check` prints the
   checklist and changes nothing. It ends with the checklist: what is left is a person's.
3. **What is left**, which the GUI's **Settings** page (Ctrl+8) also lists with a button for each the node can fix:
   the watchtower's folder trusted once (Claude Code's own prompt, which the page opens in a titled window; a folder
   above it that is trusted already covers it), gh signed in, and usage figures (a status line that writes
   `rate-limits.json`; without it the node still says whose account it is, with no figures).
4. **From any machine of the fleet:** its Fleet page hears the new node by itself; **Pair** on its row (or
   `pilot connect <host>:47731`) pairs the two (above): a person types the code of each on the other one. The rest of the fleet follows by itself, and the
   new node's rows are then steered from the merged lists of all of them, and theirs from the new one's.

**The Fleet page** (Ctrl+7 in the GUI, 7 in the TUI) is every node at once: this window's first, then every node this user
is paired with, each on a feed of its own (its event stream), then those that are not paired. A
row says the node's machine and where it is reached (a paired one where it proved its key, above), whose account it runs on and
its usage, its live sessions and how many wait on you, its flights and jobs, and its rings; a node not reached says what its
connection is doing instead. One that went without a word, as a machine does that leaves the network, is noticed within half a
minute (`NodeFeed.KeepAlive`), and looked for again. **A node that the LAN announces, or an entry of `ssh-nodes.json`, for which nothing is held is a short row at the end**
(`FleetLine.Unpaired`): its name, where it is, `not paired`, and **Pair**, which pairs this machine with it as `pilot connect` does. It has
no feed, is on no other page, and goes when it is not announced any more; this machine's own node never is one. **What is announced under a paired
node's name somewhere else, or as another node at its address, changes nothing about that node's row.** It gets a short row of its
own, `not the SE1 that is paired here`, when it says that it is another computer, or when the paired one was not reached for some
looks (`FleetWatch.LooksForItself`), as that one may have been set up anew. A paired
node also says `encrypted`, over SSH too. A paired node that did not
prove itself, or no longer lets this machine in, says so in its state and offers **Pair again** (`FleetLine.ConnectWord`; both are `fleet:<where>:connect`).
A node is on every page from the next look on after the pairing (`FleetWatch.KnowHeld`), also in a window that was open before it. The page is the per-node summary (account, usage, connection state, Pair); it has no Open
button, since the merged lists steer every node from this window (`FleetView.OnOpen` is there for a host that wants
one, and neither the GUI nor the TUI sets it). A node heard twice (on its socket and on the LAN) is one row, by its
stream. A row's **N waiting on you** is a button (`fleet:<where>:waiting`, `PilotChrome.LinkFleet`, wired in both hosts):
it opens the Sessions page filtered to that node alone (the window's node selection), the first session waiting on you
selected and the list scrolled to its head, where the waiting rows sort, so they are on screen. A node held in
`client-grants.json` but never reached (no hello ever: not connected and no node info received) offers **Forget**
(`fleet:<where>:forget`, `FleetView.OnForget`, wired in both hosts), the Settings page's held-grant Forget: the pairing is
dropped (`NodeTargets.ForgetAsync`; a machine of the fleet is taken out of it, on every machine) and `FleetWatch.Forget` removes and disposes the endpoint's feed, so the row is gone at
once and the next 5 s look does not add it back from the grants. A node still heard on the LAN is a row again from the
next look on, one to pair from; a reached node, or this window's, offers no Forget.

**A silent peer stays away over a restart.** A peer that fails longer than `stale-unreachable-hours` is away: the loops skip it until it answers. The node keeps since when each peer has failed, when it was last asked, its address and whether it was said away in `peer-presence.json` in its data folder, so a restart neither forgets an away peer nor says it away again, and asks the away ones once at the start.

#### Pairing on the Fleet page

A pairing has a view of its own (`PairingView`, one for the window and the terminal), which stands in place of the fleet while it is open, as the new-flight
wizard does on the Flights page. From the top:

- **The code to type on the other machine**, large and alone in its line, with what to open there.
- **The field for the code that the other machine shows**, with the keyboard in it as the view opens. It takes digits, blanks and hyphens. Enter sends, or the
  button under it. Under the field stands what the node said to a wrong code, and the field is empty again.
- **What has to be known first** (`PairingRow.Warning`), such as that another machine of that name leaves the fleet, then what the pairing lets in.
- Apart from all that, the button that refuses the pairing or stops it.

Each part is there when the pairing's card has it. The name of a machine never stands in one line with a code, as it has digits too. **Escape and the × shut
the view and end nothing.** An answer goes the way of every card's (`CardsView.OnAnswerWords`), and only the node knows whether a code is right: the one it waits for
is in no card.

The view follows the pairing from card to card (`PairingView.Follow`, once a frame). When the code of a machine that asked was right, it goes on to the one to type
back there. At the end it says how the pairing went, with **Close**.

**It opens by itself only for a pairing that this window began** with **Pair**, on whichever page that was pressed. Both hosts say so with the press
(`PilotChrome.BeginPairing`). When the person has gone to another page before the node has begun it, that page stays. Any other pairing, one
that another machine or an assistant began, or one whose view was shut, has a line at the top of the page with **Open** (**p** in the terminal), and its card. The
pairings are those of this window's own node, whatever nodes are picked (`CardsScreen.Pairings`), and one that stands on the page has no toast over it.

### Signing in with GitHub

This is the first part of reaching a machine from another network (#774), and **nothing uses it yet**: a machine that is signed in
can do no more than one that is not. The relay that will carry pilot's messages takes only who is signed in, so each machine signs in
once.

On the Settings page the setup checklist starts with **pilot signed in with GitHub**. **Sign in with GitHub** there shows a code, and **Copy code and
open browser** goes to [github.com/login/device](https://github.com/login/device), where you enter it. That can be on another device, which
is the way for a machine with no browser. A code is good for 15 minutes. GitHub keeps its green button grey until its page has the focus and
the button is whole in view, and then for some seconds more: click into the page first. `pilot settings setup sign-in` does the same in a terminal and
waits for you; `pilot settings setup no-sign-in` stops it, or signs out.

**The key.** It takes the Web API key of pilot's Firebase project, and pilot's downloads have that built in: GitHub's builds get it from the
repo's secret `PILOT_SIGN_IN_KEY`, and `Pilot.Node.csproj` puts it into the node. A pilot that you build yourself has it when that variable is
set at its build. Otherwise enter it once under **Sign-in key**, or with `pilot settings set sign-in-key <key>` (it is in Firebase's
console under Project settings, General). One that was entered goes before the one built in, and `default` goes back to that. Google does not
count such a key as a secret: it names the project and opens nothing. It is not in this public repo, where scanners report every key of this
kind, nor in `settings.json`, nor in any answer of the node.

- **It lets nobody in.** Who may see this node or command it is said by a pairing alone, as above.
- **Only the account that this machine's `gh` uses is kept,** told by its number and not by its name. A login of another account is thrown
  away, and the checklist says so.
- The login and the key are in Windows' Credential Manager (`pilot/sign-in` and `pilot/sign-in-key`), elsewhere in files only the user
  can read. Windows takes 1280 characters under one name, and Google says no length for a login: a longer one goes on under
  `pilot/sign-in.2` and so on (`LongSecrets`). An assistant's `set sign-in-key` is refused, as a session's words are kept.
- While somebody looks at the checklist, the node asks Google every ten minutes at most whether the login still stands, and after no
  answer again a minute later. One that Google has ended is forgotten, and the checklist says why. Where Google does not answer, or
  refuses the key, the login is kept.
- Signing out forgets the login on this machine. Google takes it until the account is disabled in Firebase's console (Authentication, Users).

`GitHubSignIn` is the node's part. GitHub's and Google's are in
[SharpAstro.Firebase](https://github.com/SharpAstro/Firebase).

### What stops a flight's pushes (CI)

The node counts each flying flight's PR's CI from the Actions API every couple of minutes and stops pushing for the flight, ringing the owner
with one For-you card (`ci-cap`: continue, land what is green, or split; `pilot flight ci-budget <flight> <answer>`), in three cases only (PIL987):

- **No progress.** The newest N finished runs of one workflow are all red and every failure of the oldest of the N is still in each later one
  (N is `flight-ci-red-runs`, 2 to 20, 3 unless set). A run's failures are its failing test names from its log, else its compiler errors, else
  its failed job names; a run whose log could not be read has no known failures and does not count toward the N. Runs of no-model reviews and
  runs finished before the owner's last `continue` are left out. Failures that differ because an earlier one was fixed do not stop it. The logs are
  read once per run and attempt, and only once a workflow has N red runs.
- **Red for 3 hours** in a row (the clock does not run while the flight waits on a person or in the queue).
- **A self-made trigger.** A run on the flight's branch came from a workflow file that triggers on `pull_request` or `push` for it at the flight's
  head while the file at its base has no such trigger (read by `CiTriggers`, plain text, no YAML package). The stop keeps the files
  (`FlightCi.TriggersStopped`); `continue` allows them (`TriggersAllowed`), so the flight's next pushes, which start that workflow again, do not
  stop it again. A file not allowed still does.

Runner-hours are counted and shown (`FlightCi`) and stop nothing. The old `flight-ci-budget` setting is gone: setting it is refused naming
`flight-ci-red-runs`, and a settings file that still holds it loads. `continue` lifts the stop and counts the streak afresh from then; a
flight an older version stopped for runner-hours alone has its stop and card lifted at the next count.

### Settings

The node's settings live in `settings.json` in its data folder, read at every start: on the LAN, its machine prefix,
repo roots, update channel and policy, jobs at once, job memory, the LAN port, and a model and an effort per kind of
session it starts (#114, #599). Each role has a range, a `<role>-range` key (`watchtower-range`, `planner-range`,
`worker-range`, `reviewer-range`) written `<default>..<max>`, each end a model and effort (`sonnet-high..opus-xhigh`).
The default is what a session of the role starts on and the max is what a deep review or a redone leg climbs to. Built
in: worker `sonnet..opus-xhigh`, watchtower `sonnet-medium..sonnet-high`, planner and reviewer `opus..opus-high`. A role's range
is this node's own, else the fleet's, else the built-in. `set node <range> <value> --fleet` sets the fleet layer instead,
pushed to every machine of the fleet and kept in the `fleet-ranges` field of `settings.json`; a peer may only set a node's fleet layer,
never its own range, so a peer's push needs `--fleet`. A leg's own `--model` or `--effort` still wins for its worker.
The fleet view's "Model ranges by role" lists each node's range; on a window that flies its own node, a line of another node
that differs from this node's gets a "Take <prefix>'s" button that sets this node's `<role>-range` to it (with `--fleet`
when that node's range comes from the fleet layer). There is no "Push to" button: a node takes no settings change from the
LAN except maintenance (`NodeApp.MaintenanceSwitch`), so a push to a peer would only be refused.
Settings from before ranges are migrated when read: each role's `-model` and `-effort` become the nearest range, with
`worker-model-max`/`worker-effort-max` and `reviewer-deep-model`/`reviewer-deep-effort` as the max. A reviewer pinned to
Sonnet with no `reviewer-deep-*` keys now runs its deep reviews on the built-in max (opus-high), on purpose: that settles
the mismatch of a Sonnet reviewer whose deep reviews had run on Opus only by a missing key. The watchtower's brief says its model, so a lighter one rings for a judgement rather than makes it. The command line wins over the
file (an autostart entry made before the file existed still pins what it names), and a key the file leaves out takes
the default; a value it cannot read is passed over, never fatal. `pilot-node setup` writes it, and so does the
**Settings** page (Ctrl+8 in the GUI, 8 in the TUI), or `pilot settings set <key> [value…]`.

`doing-lines-per-hour` (group usage, live at once, 20 unless set, 0 to 120) is the most doing lines the node writes in any hour; 0 turns them off and takes the kept ones away, and they are written only while a window is open. It is the one model call a change starts by itself (see The line a flight is doing).

The node answers the settings and the setup checks apart (#331). `GET /api/v1/settings` reads `settings.json` and the
node's own state alone, so it answers at once: the settings rows, `Restart` and `File`, and no process runs. The setup
checks run programs (`netsh`, `gh`), so they have their own route, `GET /api/v1/settings/checks`: `SetupChecks`, the
checks as the node last measured them with `CheckedAt`, the time they were measured, and per check `Runs`, what reading it
runs (`runs netsh`, `runs gh, which asks GitHub`) for a page's "checking…" line. They are cached for 10 seconds;
`?refresh=true` runs them again, and `setup node <check>` refreshes them after its fix. That takes seconds, so `?held=true` gives
the last measurement at once, however old it is (`HeldChecks`; it is kept in `setup-checks.json` in the data folder, as a node restarts
at every update). The page puts those rows up first, as "checking…", and so every group is where it will be. When something above the
view still changes its height, the list is scrolled by as much, so what the person looks at stays in place (`KeepInPlace`). At the
very top it is not: there the page is read from its first row. A paired machine reads both routes
too (a grant's on the LAN): a secret's row says only that it is set. Changing a setting stays this machine's. `set node <key> …` answers with the changed setting's new row in `CommandResult.Setting` (a `SettingRow`, as the page
would show it after the change, on every path that saved it, the command-line-wins one included), so a page shows the new
value from the answer and need not read the page again. `pilot settings` reads both routes and prints the checklist and
the settings.

**Groups and conditions (PIL1896).** Every setting names its group where `NodeSettingsCommands.BuildRows` describes it (a required
argument of `KeyRow`, so a key without one does not compile): This machine, Usage limits, Models, Flights and merging, Trackers, Jobs,
Autopilot and watchtower, When something counts as stale, Clean-up, Cloud benches, in that order (`SettingGroups.All`, each with a
hint). The answer carries them as `SettingsPage.Groups` and the settings ordered by group, then by the order of `NodeSettings.Keys`;
each row has `Group`, `Condition` (the other key and the values it must have, must not have, or that it holds any value), `Needed`
(must be given once it applies) and `Differs` (the running value differs from the default, told by meaning as the chosen choice is:
`4.0` is the default `4`). All are optional, so `NodeWire.Version` stays, and a client that ignores them draws every setting. The one
function `SettingApplies.Why(rows, key)` (Pilot.Contracts) says from the rows alone whether a setting applies and, if not, why in
words (`Bench Azure sign-in is az-login`); a condition holds only if the setting it points at applies too. The pairs: `bench-*` on
`bench-cloud` on; `bench-sp-app-id`, `bench-sp-tenant`, `bench-sp-secret` on `bench-auth` service-principal; `lan-port`,
`accept-fleet-flights`, `adopt-after` on `lan` on; `autopilot-ci-grants`, `autopilot-stall-minutes`, `autopilot-investigations` and
`investigator-range` on `autopilot` on; `maintenance-idle` on `maintenance-every` not off; `maintenance-prune-hours` on
`git-prune-days` not 14 (outside the window git keeps two weeks, so at 14 the window changes nothing); `priority-start-limit` on
`priority-repos` having an entry; `jobs-per-repo`, `job-memory`, `heavy-memory` on `max-jobs` not 1 (with one job at a time none can
hold anything; auto is not 1, so they apply under it). `max-jobs` and `jobs-per-repo` take a number, `auto` or `auto:<n>` (see Jobs above); `job-memory` is, under auto, only the floor for a kind with no history (a kind that has run before needs what it measured). Not conditions, since each still works on its own: the `watchtower-compact-*` and `watchtower-chat-messages` keys
(the watchtower runs with autopilot off too), `git-prune-days` and `package-age-days` (a sweep asked by hand uses them),
`update-channel` (`pilot update` by hand uses it), `shortcut-token` (an sc-N flight needs no `repo-trackers` entry).

`pilot settings` prints a heading per group with how many of its settings differ from the default, then the rows that apply, then for
the hidden ones with a saved value a line such as `1 hidden setting has a saved value: bench-sp-app-id (Bench Azure sign-in is
az-login)`, so nothing saved is lost silently. `pilot settings --all` prints every row, a hidden one with `hidden: <why>`. The key and
value columns are as they were. `pilot settings set <key>` takes a hidden key as ever.

**The Settings page's groups (PIL1896, `SettingsView.Groups.cs`).** The page draws a heading per group: a fold mark, the title, how many
of its settings differ (`Jobs, 2 changed` is drawn `Jobs  2 changed`) and the group's hint, under the title on a narrow window. The whole
heading is the button. From the keyboard Up and Down walk the headings (with no field holding the keyboard), the one reached is lit and
brought into view, and Enter or Space folds or opens it; a press of the pointer takes the light away again. `Piece`/`Filter` stay the one way the list is built, so search, counts and
the jump list read the same pieces. With nothing remembered **This machine** is open and the rest are folded; the open groups are kept
in `gui-settings.json` as `settingsOpenGroups` (a nullable member: a file from an older build, or a missing one, reads as the default;
an empty list means all folded). pilot-tui keeps them for the run only. Rows without a group (a node older than the groups) stand under
one open **Settings** heading, and a row whose group the node did not name under **Other settings**.

A setting that does not apply (`SettingApplies`, the one rule, never copied) is not drawn. At the end of an open group a line says
`1 hidden setting has a saved value, show`; pressed, those settings are drawn in place with `Hidden: <why>`, still editable and undoable,
and the line becomes `1 hidden setting shown, hide again`. A folded group's count includes them. A press that changes what applies (the Cloud benches switch, `lan`,
`autopilot`) shows or hides its dependants from the answered row at once; a setting that waits for a restart counts as what was saved, and
its switch shows that too (`SettingApplies.Meant`). **Cloud benches** is one switch, `bench-cloud`, the first row of
its group: off, nothing else of the group is drawn but the saved-value line; on, the rest follow and `Still needed: Bench subscription,
Bench resource group` stays under the rows while a needed setting has no value.

Search ignores the folds and the conditions: a match in a folded group is drawn under its heading, a hidden one with why it is hidden,
and clearing the query puts the folds back as they were. On a window at least 1100 wide a **jump list** stands beside the settings
(`JumpListWidth`, 200): the groups, then Setup, Desktop cat, Notifications and Grants (the groups lead, as the list is there for them, though
Setup stands above them on the page so that what is not set up is seen first). Pressing one opens it (a folded group) and scrolls
it into view (`ListScrollController.RevealExtent`); a mark shows where you are, the list does not scroll with the page, and it is left out
on a narrower window where it would squeeze the rows. In the terminal the same tree is drawn in cells (`TerminalFrameTests`), the
headings as buttons (`settings:group:<key>`).

A role's range, and the job limits, are in force at once (the next session of that kind starts with
them; a waiting job starts as soon as the new limit allows). So are `maintenance` and `accept-fleet-flights` (#177),
two switches, `on` or `off`. While `maintenance` is on the node takes no new flight: a `create-flight` is refused with
`<machine> is in maintenance: it takes no new flights`, and its flights are moved out (see **Moving a node's flights out**
below) rather than left to carry on: a flight's leg flying finishes, reviews and landings of what is here carry on, jobs
carry on, but no new leg starts here. `accept-fleet-flights` (off unless set) says the node is willing to
take a flight another node of the fleet routes to it. Both are in `GET /api/v1/node` (`Maintenance`,
`AcceptsFleetFlights`), and `pilot status` prints a `maintenance` line while it is on. `set node maintenance on|off` is
the one setting a LAN grant may change (the Fleet row menu's way); every other `set` and `setup` stays this machine's.

The `autopilot` setting is back with its v2 meaning (PIL1285): while on, the watchtower runs with a standing goal (Sonnet keeps
watch, Opus thinks, the person only as a last resort). It is per node, off by default, in force at once, and only the person
changes it (`pilot settings set autopilot on|off`, or the top bar's Autopilot switch): an assistant, the lookout and a flight's
session are refused with "autopilot is the person's to change". The file stores it as `autopilotGoal`, a new member, because
before PIL1271 `autopilot` was a different switch; a settings file still holding that old member loads with it ignored, so no node
wakes up with the standing goal on after an update. It is in `GET /api/v1/node` and the node row (`Autopilot`), `pilot status`
prints an `autopilot` line, and a remote node's switch in the GUI shows the state and does not click (the setting is that machine's).

`autopilot-ci-grants` (a number, 0 to 20; 1 unless set) bounds what the watchtower spends on its own while autopilot is on: it may
let one CI-stopped flight go on (`pilot flight ci-budget <flight> continue --why <evidence>`) at most that many times per local day.
A further grant that day is refused with a line saying it is the person's, and the watchtower rings them. With autopilot on the lookout
also runs `create-issue`, `create-flight` and `go-around` on a `--why` that names evidence (a job id, a card id, a commit, a run); each
leaves a Handled line and a decision with that why. With it off they are refused as before. `rerun-checks` is the exception: the lookout
runs it with no why, the switch on or off, as it did before PIL1285. `go-around` takes the worker's reason as its words and the evidence
as `--why` (over MCP: `reason` and `why`).

Autopilot v2 has two tiers (PIL1285). **Sonnet keeps watch**: the watchtower, woken by a new card, a flight with no progress for
`autopilot-stall-minutes` (60 unless set), a peer node going offline or coming back, and a repeated failure; the repeat detector turns
the second card of one fault kind (never a routine kind: the digest, the usage-week card, a PR's pr-ready lifecycle cards and a
session's waits recur by design) or the second failure cause on a flight into one "find the cause" task instead of a third press. Each wake is
said once: a stall said is kept with the watchtower's tells (`watchtower-told`) while its flight is in the air, so a node restart does
not say it again, and a move of the flight starts a new one; a restarted node only notes each peer's first sight, so no peer wake
is said again either. **Opus
thinks**: the `investigator` role (`investigator-range`, `opus..opus-high` unless set, separate from the watchtower's range) is a short
session the node starts with the evidence in its brief, on a find-the-cause task, a flight past its stale bound, a card about to ring the
person, and the digest (#1701): an open digest is taken only when it carries news, an item (a landed flight, a Handled line of a kind that is not routine, a Parked flight, failed leg, open card or follow-up, a stale item, each keyed by what it is about) that the digest an investigator last decided did not already list. Routine is the investigator's own Handled lines (start, join, outcome, gate, allowance), a peer going away and coming back, an idle-maintenance run, an archive-sweep summary, a successful self-update, a disk sweep, a fresh watchtower and its wait to start, a branches line that deleted and failed nothing and the whole part about what the node did and spent; a digest with none but those starts no run (the log says which digest it was compared with), so a run no longer feeds the next digest's run. A low disk, a failed watchtower start and anything that rings stay news. A run released with no outcome decided nothing, and a restart reads the decided digest back from the store. A run ends with exactly one outcome: an issue plus a flight (`pilot investigated <subject> issue`), an action
recorded with its reason (`action`; on a card about a process, an issue or action outcome also holds that process for a day as a person's dismissal does, PIL1709; likewise a worker's wait on a person, until the wait changes or the worker works again, PIL1768; a person's dismissal of such a card holds only that one wait, so a changed question or a later wait rings again; likewise a worker's stall (worker-idle), until the worker takes a turn, PIL1988), or one notification to the person that says what was tried (`ring`). A nothing-to-plan card whose report still stands (no wait for a PR) is not closed by `issue` or `action`: it moves to For you with the run's words, as only the person can withdraw the flight, and the watch raises such a card again, once per node run, when the node had closed it (#2167). An issue outcome naming a flight it made holds the stuck leg for it only when that flight is in the leg's own repo, the leg was started before the run and its worker is stuck (not working); a leg it started again during the run, a working worker or a flight of another repo holds nothing without `flight create --unblocks` (#1721, #1768, #1939). With autopilot on nothing rings
the person unless a run decided it. What a run's own session flags (`raise <subject> for-you`) is raised held (`CardRow.Held`: open, in Handled, shown, counted and notified by no client) until the run ends: with `issue` or `action` its title and words are quoted in the run's one Handled line and the card is closed and taken out of the live state (`pilot card show` still finds it); with `ring`, a timeout, an ended or crashed session, the switch turned off or a node restart with no live run it is shown in For you, with one line saying why (pilot #2220; a restart that adopts the run gives it its flags back). So a run ends with `ring` when the person has to do something (a run live when the node restarts is taken up again by the next node from its start line and its live session, its outcome accepted and its time counted from its start; a session whose outcome was in already is ended; a card waiting with no live run still rings at the next node's first look, saying so; the day's
count and the triggers taken are read back from the start lines the runs leave). An investigator runs `create-issue`, `create-flight`, `go-around` and
`rerun-checks` on a `--why` naming evidence, never `ci-budget`. `autopilot-investigations` (8 unless set) bounds the runs per local day; past it one card says so. That card closes when the local day turns, and its button (`allow-investigations`) allows twice as many runs for the rest of that local day only: the allowance is kept in state across a restart, lapses at local midnight and leaves the setting as it is; `pilot settings set autopilot-investigations <n>` raises the bound for good.
There is one autopilot per node: each node's own setting and its own watchtower, with no fleet-wide switch.
The digest has an Autopilot part while the switch is on: what the watchtower and investigators did, filed and escalated, line by line with
each why, and the investigator role's tokens for the period from the spend ledger (the ledger prices no cost, so only tokens are said).

Two per-repo settings (#254) are lists, keyed by the repo's folder name and in force at once, like `priority-repos`:
- `repo-trackers` takes `repo=tracker` entries (`pilot settings set repo-trackers bullclip-backend=shortcut`), `tracker`
  being `github` or `shortcut`. A bare number given to `create-flight` for that repo is a story of that tracker; a repo
  left out means GitHub. A later entry for a repo replaces the earlier one.
- `no-auto-merge-repos` names repos whose PRs the node never merges by itself, always (`pilot settings set
  no-auto-merge-repos bullclip-backend`). An assistant's `merge` of such a flight is not run directly: it raises the
  For-you confirm card, and the asking session is told the answer. So does a `set` of an assistant's that takes a repo off
  the list; one that adds a repo runs at once. A passed flight's
  PR-ready card there rings the controller as for any repo. The person's own merge (the card's **Allow**, the **Merge**
  button, `pilot flight merge` by hand) is not held.
- `merge-batch` (`on` or `off`, off by default) merges a repo's ready merge queue entries as one batch: a branch of the base
  plus each PR, its CI run once on a draft PR from it, the PRs landed together on green by the node's plain push of the base.
  Only where the node may push the base: every entry merged by `merge`, and a base with no merge queue and no branch protection
  or rules (a queue repo batches by its own ruleset's group size). A red or conflicting batch, or one whose CI never starts,
  falls back to one at a time.

`shortcut-token` is in force at once, and the setup checklist has an optional **Shortcut token** line saying whether one
is present (the variable or the setting).

`sign-in-key` is in force at once too, and the one setting that is not in `settings.json`: it is kept with the user's secrets
(**Signing in with GitHub** above).

A `create-flight` that reaches a node in maintenance goes to a willing node instead (#177). The candidates are the
nodes this node holds a grant for (`client-grants.json` beside its data, what `pilot connect` saved; the
`PILOT_CLIENT_GRANTS` file in a test). A node qualifies when it is reachable, accepts the grant, is not in maintenance,
has `accept-fleet-flights` on, and has a checkout of the same GitHub remote under its repo roots (its `repos` route;
paths are each machine's own, so the repo is found by its `owner/name`). Among those the one with more 5-hour
headroom wins (a window that has reset counts as all of it, a node with no figures comes last), then the one with
fewer flights in the air. The node sends `create-flight repo/<the peer's checkout> <issue> [title]` to it, returns the
code the peer made, raises a Handled card, and says where it went in the result's way (`PIL180 is flying on DE1: SE1 is in
maintenance`), which `pilot flight create`, the MCP tool and the new-flight wizard show; the flight lives on the peer
(its code is not in this node's flights). A peer that refuses the flight leaves it to the next. With none willing the
command is refused, naming each node and why it did not qualify (`in maintenance`, `not willing`, `unreachable`,
`no grant`, `no checkout of <owner/name>`); with no other node known, it is refused with the maintenance reason alone.

**Handing a flight to another node (#376).** Routing moves a flight that does not exist yet; `receive-flight flight/<code>
<record>` moves one that does, so a node can take over a flight another node hands it. The record (`FlightMove`, JSON, the one
argument) is the flight's whole row (its PR, its review), every leg with its report, checklist, artifacts and go-arounds, the
cards about the flight still open, the sending node's prefix, the last leg done there, and the repo's GitHub `owner/name`.
The plane is not in it: the sender pushes the flight's branch first (`FlightMoves.Gather` builds the record,
`IFleetPeer.SendAsync(move, who)` hands it over, under the grant it holds for the peer). The receiver:
- refuses unless the command comes from a machine of its fleet (the legs and their checks run here; a node over SSH, which is in no fleet, takes a flight from
  whoever its own person let in), it is not in maintenance (`<machine> is in maintenance: it takes no new
  flights`) and has `accept-fleet-flights` on, it does not have the code already (`TIA900 is already here (landed on DE1): a code
  is one flight on a node for good, unless the flight moved away from here and comes back`), with two exceptions. **The same
  hand-over again** (a flying row here, `MovedFrom` the same sender, the same branch, and the record's `Head`, the commit the sender
  pushed, in the plane's history, which may have flown on since) is answered Ok again with the same `Made` and `Way`, and changes
  and starts nothing: a sender that did not hear the answer may ask again. **A flight that comes back**: a row that is `Landed`
  with `MovedTo` is the line the flight left, and the hand-over replaces it (the plane is made again on the kept local branch,
  fast-forwarded to the pushed head, as `Planes.MakeFromBranchAsync` does); any other row for the code is still refused. No leg of the flight is flying (it is handed over once the leg
  has finished), the flight is flying, and it has a checkout of the repo's GitHub remote under its repo roots (`<machine> has no
  checkout of <owner/name>`); a branch the sender did not push is refused too (`<branch> is not on origin of <checkout>`). A
  refusal changes nothing: no flight, leg, card or plane is left. A repo without `PILOT.md` on origin's default branch, or whose file could not be read, is refused too (**A repo without PILOT.md does not fly**);
- makes the plane in its own checkout from the pushed branch (`git fetch` of the branch, then `git worktree add` of
  `<checkout>/.claude/worktrees/<code>` on `origin/<branch>`), so the worktree stands at the pushed head, and the flight's
  `RepoPath`, `Worktree` and `Branch` are this machine's own;
- puts the flight, its legs as they were, and the open cards about the flight (raised again here, numbered by this node; of their
  buttons it takes over those for an ordinary step of this flight, its legs or its PR and the card's own dismissal, and says what each does from its own table: a button runs as whoever presses it here, and its words are the sender's; one that goes past a
  gate, a leg's validation, a package it waits for, the notes of its review or the stop of its CI stays behind and is given by command), and
  records where it came from in `FlightRow.MovedFrom` (`From`, `AfterLeg`, `At`, journaled with the row; `FlightMoved.Text` says it
  for every client: `moved from SE1 after leg parser`), plus a Handled `received` card saying the same;
- answers first, then takes the flight's next step by the node's ordinary advance (`LegCommander.AdvanceFlightAsync`, the sweep's own
  step for one flight), off the reply path (`FlightCommander.AdvanceOffReply`; one that throws is a Ring `next-step` card, not a
  failed receive, and the sweep takes the step again): the next planned leg starts (a leg after a done one with its validator first, as anywhere), or the PR and its
  review once every leg is done. A leg taken out by anyone but the node that leaves every leg done and no PR does not lay the flight (pilot #1839): the sweep opens no PR and starts no reviewer, and a For-you `ready-to-lay` card offers Open the PR; planning a leg or opening the PR closes it. The result's `Made` is the code and its `Way` the same words as the card.

`adopt-flight flight/<code> <node>` (`pilot flight adopt`) takes a flight over without its node, from this node's last copy of what that one flew, once it has been
silent for `adopt-after`. It keeps to the same rule: of a machine outside the fleet no flight is adopted, and the refusal says to pair the two both ways or to plan the flight anew here. Nor is one adopted into a repo without `PILOT.md` (**A repo without PILOT.md does not fly**).

An artifact a leg recorded keeps the sender's path or URL: the images it names are not copied to the receiver. The ones already in the PR keep their link there.

**Moving a node's flights out (#376).** A node in maintenance hands its flights to the fleet at a leg boundary, by the node's own
sweep (`LegCommander.AdvanceAsync`, the minute's `AdvanceAllAsync`, and the moment a leg's `finish` says done), and by hand with
`move-flight flight/<code>` (`pilot flight move <code>`, the person's alone; it works out of maintenance too).
- **When.** The leg flying finishes first (a hand move of a flight with a leg flying is refused: `TIA900/parser is flying: a flight
  moves once its leg has finished`); in maintenance the sweep starts no new leg (nor the validator that reads one). A flight is due once
  nothing of it is flying or being started: its legs done or planned (the next one is the receiver's to start), no reviewer
  reading, no session of it working, no validator reading, no package it holds for, no overlap's answer pending, and no failed leg.
  A flight due is moved instead of taking its next step (its next leg, its PR, its review), so a flight whose PR is open and
  reviewed, waiting for its merge, moves too, with its PR, review and merge-when-green as they are.
- **Make-safe** (`LegCommander.MakeSafeAsync`), under the flight's `Calling` guard with the lock let go: the plane must be clean
  (`git status --porcelain`); origin's head of the branch is read (`git ls-remote`); a remote head the plane does not hold is a
  refusal (`the push was refused, the remote holds commits the plane lacks`), never overwritten or forced; otherwise the branch
  is pushed `git push -u origin <branch>`, with no `--force` and no lease, after GitHub's auto-merge on its PR is checked off
  (nothing is pushed when origin has the plane's head already); then origin's head is read back and must equal the plane's head.
- **Choice and send.** The target is chosen as `create-flight` routing chooses (`FleetChoice`: not in maintenance, willing, a
  checkout of the repo's GitHub remote, then by headroom and flights in the air; no label preference yet, as #255's labels are not
  here), and the flight is sent with `receive-flight` to each willing node in turn, its record as `FlightMoves.Gather` makes it, without
  the sender's `MoveFailure` or its `move-failed` card.
- **One node only.** From the check that nothing of it is flying until the move has ended, no session of the flight starts here
  (`start-leg`, a go-around, a planner or a reviewer are refused `the flight is being moved to another node`), and its PR verbs are
  refused as for any call out. Once the receiver has answered that it took the flight, the sender records at once (under its lock,
  before anything else) `FlightRow.MovedTo` and puts it `Landed`, as a folded flight is: its plane is removed (its branch stays),
  its sessions stopped, its cards closed with a Handled `moved-away` line naming the node (`TIA900 moved to DE1 after leg parser`),
  and its `pilot node:` label taken off the item (the receiver adds its own). `pilot status` and the Flights page say `moved to DE1`
  in place of `landed`, and a flight that waits for it keeps waiting. A flight that moved away may come back to the node it left
  (the receiver replaces the moved-away row, see above).
- **A write to a peer (pilot #2067).** A command this node hands to a peer (create-flight routing first) goes through `PeerCommands`: it carries a
  request id scoped to that peer (`<the caller's id, or a minted one>@<peer>`), gets `HeldTokenFleet.WriteBudget` (30 s, past create-flight's
  p95 of about 11 s, so two tries fit under the sender's own 90 s reply deadline) in place of the 8 s read budget, and when its answer is late
  (or the connection drops after it was made) it is asked once more by the same id: the peer runs a command once and hands the repeat the first
  run's answer. A late answer is not a failure of the peer (it connected), so it starts no away clock. The person is told what the peer did:
  a made flight by its code; a refusal as a refusal; a peer silent on both tries as `DE1 took create-flight and has not answered within 60 s: it
  may have done it; pilot status --node DE1 shows whether it did` (the time waited is left out when nothing was waited on, two dropped
  connections, never `within 0 s`), with the create sent to no other node; a `Waiting` answer as taken and still
  being made; and `unreachable (why)` only for a peer that could not be connected to (refused, host not found, the 5 s connect timeout, or
  away), which is when the next willing node is tried. A routed create holds this node's create lock for the whole send, so with a silent
  peer other creates here queue behind it for up to the 60 s.
- **A reply that did not come.** A receive-flight has its own budget on the wire (`HeldTokenFleet.HandOverBudget`, 100 s, past the
  receiver's 90 s reply deadline), not the 8 s of a read, and the receiver answers before its advance runs. The sender takes only an
  Ok answer with no `Waiting` as taken. An answer that is `Waiting` ("still running"), a timeout, or a dropped connection is an
  **unknown outcome**: the sender asks that node what it holds (its snapshot's flights; it holds the flight when it has the code,
  `MovedFrom` this node, and no `MovedTo`). Held, and the flight moves as above. Not held, or the node cannot be asked, and the flight
  stays here with `FlightRow.MoveUnknown` (`To`, `Endpoint`, `Since`) and a `MoveFailure` saying `may have moved to DE1: ...`, with
  the Retry move card; it is sent to no other node meanwhile. **It is flown by nobody**: the sweep does not advance it (no leg, PR
  or review), a hand `start-leg` or any session start is refused (`it is not known yet whether DE1 took the flight`), and a hand move
  is refused until it is known. Each sweep asks again (`LegCommander.SettleMoveAsync`): held, and it moved; not held once
  `MoveSettle` (5 min) has passed since it was sent (the receive is not cancelled when the sender goes, so a node that does not hold it
  yet may be about to), and it is an ordinary failed move (`did not move to DE1`), the flight staying here and retried by the card. A
  retry that reaches a receiver that did take it after all is answered Ok by the idempotent receive, so the flight is recorded moved and
  never flown on both nodes. A connection refused or a host not found (the request never arrived) is a plain "could not be reached".
- **Failure.** Any failure (dirty plane, a push refused or behind the remote, origin's head not the plane's after the push, no node
  willing, none known, a receiver that refuses or cannot be reached) keeps the flight here and no new leg starts while the node is in
  maintenance. `FlightRow.MoveFailure` says what happened and what to do (`PIL294 could not move to DE1: the push was refused, the
  remote holds commits the plane lacks. Merge them in, or move it again.`), and a Ring `move-failed` card carries the same with a
  *Retry move* choice that runs `move-flight` again (the card stays open while it runs, and a second failure rewrites its text). The
  sweep does not retry a failed move by itself; the flight's PR and review go on here as they do anywhere. Once the flight goes on
  here again (the node is out of maintenance and its next step ran) the failure and its card are dropped.

Any other setting's change restarts the node to run with it at once, whatever jobs run or wait, once the running commands
are done, 2 minutes at most (see Install and update; a job runs detached
from the node and the next node follows it again, and the answer says how many carry on: ` (2 jobs carry on under the
next node)`, as an update's says `; 2 jobs carry on`): the node starts its successor with its own arguments and
`--after <its pid>`, and stops, as a self-update does (under its systemd unit it only stops, and the unit restarts it), so flights, sessions and the watchtower carry on and clients
resume their stream. A setting the command line gives is saved but says it does
not count until the command line stops giving it.

Above the settings, the page has the setup checklist: started at logon, Claude Code's hooks for this binary, on the
LAN, the firewall's two port rules (UDP discovery port, TCP LAN port; Windows; any binary at any path is let in), the watchtower's folder trusted (read from Claude Code's own record,
a folder above it counting), gh signed in, and usage figures. Each says how it stands; those the node can fix have a
button (`setup node <check>`): the logon entry, the hooks, the LAN, the firewall rules (one elevation prompt, which
replaces an earlier install's per-program rule with the two port rules), the Windows Defender exclusions (below), the trust prompt (opened in a window titled for what it is), the crash-dump setting (Install and Remove, one elevation prompt each), gh's sign-in (a window that runs `gh auth login`) and the hooks' and the merge guard's URL in `allowedHttpHookUrls` (**Allow the URL**; where the hooks or the guard are missing too, the same press installs them and the button says so, **Allow and install hooks**). A row that asks for something the node cannot do for the person (a runaway-agent clone, the Shortcut token, a status line that writes the usage figures) says so and has "Show the commands" or its own setting. What such a press runs as administrator stands on the command line that Windows asks about
(`ElevatedScript`): the script itself, or, for one too long for that, the SHA-256 of the file it is in, whose text runs only when it is that one. Every such script first names the folders its modules come from: PowerShell's own, Program Files' and the system's, never the person's. `pilot settings`
prints both. The route and both verbs are this machine's only: a grant from the LAN never reaches them, and nor does
the watchtower.

The **Windows Defender exclusions** check (`setup node defender`, optional, Windows only) reads `Get-MpPreference` and lists
the folders a build machine wants left unscanned that are not excluded yet: each repo root, the NuGet package folder
(`NUGET_PACKAGES`, else `~/.nuget/packages`), the node's data folder, `~/.claude` and the dotnet root. A folder on a Dev
Drive is skipped (Defender's performance mode covers it), and it is fine when Defender is not the antivirus in force. Its
button runs one elevated script of `Add-MpPreference -ExclusionPath` lines (Defender's module loaded from the system's folder by its path), so one prompt; `pilot settings setup defender
--processes` adds `-ExclusionProcess` for `pilot-node.exe`, `dotnet.exe`, `MSBuild.exe`, `VBCSCompiler.exe`,
`testhost.exe`, `git.exe`, `git-lfs.exe`, `git-remote-https.exe` and every `*Tests*.exe` test runner built in a `bin` folder
under the repo roots too. Defender shows its exclusions to an elevated process only, so from the node the check may not be able
to tell and says so, offering the (idempotent) fix.

The **Merge guard** check (`setup node merge-guard`, not optional) says whether `~/.claude/settings.json` has the merge
guard for this binary: a user-wide `PreToolUse` hook on the tools that run a shell line, and on `Grep`, `Glob` and `Read` (matcher `Bash|PowerShell|Monitor|Grep|Glob|Read`) running
`pilot-node merge-guard` (see Hooks). It is TODO until its button (or `pilot-node setup`, or `pilot settings setup
merge-guard`) installs it; a guard for another path of the binary, or an older one on fewer tools, fails it until the
fix replaces it, and a second install changes nothing.

The **Claude Code permissions** check (`setup node claude-permissions`, not optional) reads `permissions.allow` in the same
user settings file and lists which of pilot's allow rules are missing, so an unattended session is not stopped at a permission
prompt for its own commands. The rules, each for both `Bash` and `PowerShell`: `pilot <verb>:*` for `update`, `node`, `answer`,
`dismiss`, `settings`, `job`, `jobs`, `cancel`, `leg`, `flight`, `review`, `tell`, `say`, `cards`, `status` and `sessions`, and
the node's own binary and the `pilot` CLI beside it by full path (`<path>:*`), so a restart by path is allowed. A rule counts
as present when the list has it, the whole tool (`Bash`), or every pilot verb (`Bash(pilot:*)`). The check names how many are
missing and which. Its button (`pilot settings setup claude-permissions`) first copies the file as it is to
`settings.json.pilot-bak` beside it, then appends only the missing rules after the entries already there, creating
`permissions.allow` when absent and touching nothing else; with nothing missing it writes nothing and makes no backup, and a
file that is not valid JSON (or whose `allow` is not a list) is refused and left byte for byte as it was. Allowing a command
only lets Claude Code run it: the node still refuses a caller without the role, and merges and a person's cards stay guarded by
the node and the merge guard.

The optional **Claude Code MCP server** check (`setup node mcp`) reads `mcpServers.pilot` in the profile's `.claude.json`
(where Claude Code keeps user-scope servers) and is ok when it runs the `pilot` CLI beside this node with the args `mcp`, or
`--node-socket <socket> mcp` for a node off the default socket, so a session a person starts has pilot's tools (the sessions
the node starts get their own config, hence optional). A missing entry, an entry for another command or transport (the line
says what it runs) and an unreadable file each read their own way. Its button (`pilot settings setup mcp`) runs
`claude mcp add --scope user pilot -- <pilot> mcp`, after `claude mcp remove --scope user pilot` when the entry is for
something else, then reads the file again and reports success only when it holds the right entry. `claude` not on PATH, no
pilot binary beside the node, or an add that fails after the remove each say what happened and the command to run by hand;
an entry that is already right starts nothing.

The optional **User skills** check (`setup node user-skills`) says whether the Claude Code skills the node carries are
current in the profile's `skills` folder (`~/.claude/skills`, or under `CLAUDE_CONFIG_DIR`). They live in
`src/Pilot.Node/UserSkills/<name>/`, embedded in the binary (`UserSkills`), today two: `merge-queue`, which reads a PR's place
in a GitHub merge queue (something `gh pr view --json` cannot see) and says what to do around the merge guard, and
`flight-watch`, the person's own sweep of the node (run as `/loop /flight-watch`): unblock what is stuck, clear stale cards,
and fix the flight system by hand PR when it is the cause. `pilot-node setup` installs them,
and so does every node start, so a release that changes a skill reaches the machine with its update.
Each folder pilot writes carries `.pilot-installed`, the hash of what it wrote: a folder without it is someone else's, and
one whose files no longer match it was changed by hand; both are kept and named by the check, never overwritten. The
setting **user-skills** (`set node user-skills on|off`, on by default) turns it off, which also takes out the skills pilot
wrote and nobody changed.

One more optional check is **Guard hooks** (`setup node guard-hooks`): it says whether three generic guard hooks
are in `~/.claude/settings.json`: `big_read_guard.sh` (refuses a whole-file `Read` and a bare `cat`),
`fat_result_notice.sh` (says a tool result was unusually large) and `pgrep_self_match_guard.sh` (refuses an inline
`pgrep -f`/`pkill -f`). It counts a guard wired by hand in any spelling (`bash path`, quoted, `$HOME/...`). Its button
takes the scripts from a `runaway-agent` clone (the guards' source), the first `source/repos/*/runaway-agent` under the
user's profile that has all three, copies them into `hooks/` beside the settings file, and adds a
handler each under the event and matcher of its `settings-fragment.json` (PreToolUse for the first, PreToolUse on
`Bash` for the third, PostToolUse for the second), leaving the rest of the file alone. A guard already wired is not
added again, a script already there with the same content is not copied again, and a second run changes nothing. The
copies would otherwise go stale, so while a clone is found, a script in `hooks/` that differs from the clone's fails the
check too, its line naming the scripts older than the clone, and the button copies them afresh. With no clone the line
says to clone `github.com/DrawboardLtd/runaway-agent` beside the others, and there is no button. Only these three
guards are offered; pilot budgets legs at the session level.

A third optional check, **MSBuild node reuse off** (`setup node build-rsp`), says whether the clone's
`machine/Directory.Build.rsp` is in the user's home folder. MSBuild reads one found by
walking up from the project, so every build under home, a flight's included, runs with `-nodeReuse:false` and its worker
nodes exit with the build; idle nodes had held worktree folders (a removal refused on 15 Oct) and about 40 GB. The
checklist shows it installed, missing, or differing from the clone's copy. Its button copies the file from the same
clone the guard hooks use; a file that differs is first copied to `Directory.Build.rsp.bak-<UTC timestamp>` beside it,
one that is the same is left alone, and so a second run changes nothing and makes no backup. With no clone the line
says to clone it, with no button (a file that is there then passes, as there is nothing to compare it with); a clone too old to have the file says
so, also with no button.

Below the settings, a **Grants** section (#118) lists, from the same rows and pills, the grants this node has given
(label, since when, from the node's grants route) each with **Revoke**, which sends `revoke-grant` for that id, after which
that machine sees and commands nothing here (the list reads again after it, and on opening the page); and the nodes this
user was paired with (the file `pilot connect` writes) each with **Forget**, which drops that: the node's
rows leave the merged lists, and the Fleet page offers to pair with it, from the next fleet tick (Forget asks for it at once). Each row says that
it is encrypted, and of a machine of the fleet that either button takes it out of the fleet, on every machine.
`pilot grants` and `pilot revoke` do as before.

## Script review

Every job a session, an assistant, the lookout or the watchtower hands the node (`run`, a kept job's `--restart-if` line, `bench`'s fetch and
command) and every leg check is reviewed before it runs (#224). `ScriptGate` asks `IScriptReviewer`: the shell's own parser first, then one Haiku
call with a fixed prompt. A destructive line (`rm -rf`, `Remove-Item -Recurse`, `git branch -D`, a force push, `git reset --hard`,
`git checkout -f` or `--force`, `git switch -f`, `--force` or `--discard-changes`, `gh pr close`, a kill) needs an `# evidence:` comment naming the
thing and how it was shown safe, or a guard that exits before it.
**The node's scan knows only certain commands** (#2246). It hands the model what it found and says that a line it does not list may still delete or
overwrite, so is the model's to judge; a guard it did not see is named "none seen". Some things it lists and never refuses by itself: a bash or sh
`>|`, `1>|` or `2>|` to anything but `/dev/null`, since an overwrite in some folders needs no evidence (below). `git checkout -- <path>` and
`git restore` are not in its list.
**A guard** is an exit that runs when a check fails: `test || exit 1`, `cmd -or exit`, or an `exit` in the block such a check opens
(`|| { echo no; exit 1; }`, `if ...; then echo no; exit 1; fi`, `if (...) { Write-Output no; exit 1 }`, an `else` too), on one line or several,
with other plain commands before it. No guard is an exit in quoted text on one line, or one behind `&&` or `||` or in a nested `if`, loop or
function inside the block. **A guard counts up to the end of what holds its check:** inside an `if`, `else`, `case`, `switch`, `catch` or `&&`/`||`
block, a `( ... )`, a `$( ... )` or a pwsh `@( ... )`, only for the lines up to where that ends; a loop or a function body does not end it. A line that holds a destructive
operation is no guard.
**The text of `bash -c` and `sh -c`** (also `-lc`, a path or `.exe`, and nested a few deep) is read on top of the lines, at the script's own line
numbers, with that line's evidence.
**A text of more than one line in quotes or a heredoc** (what `ssh`, `wsl` or `bash <<'EOF'` is given) has its own guards read too. They count for
that text's lines alone, since its exit leaves only the shell that runs it. The text is read as the shell named before it, else as the one whose
block words it has (`then`, `fi`, `done`, `esac` for bash), so a block that ends inside it ends its guards there.
**An overwrite in the scratch folder needs none** (#2152): `>`, `2>`, `Set-Content`, `Out-File`, a file opened to write or a program's `-o`, when
the text shows by full path that the target is inside the scratch folder of the session that hands the script over
(`<Claude profile>/jobs/<id>/tmp`), or inside a folder the script itself makes new in this run (`mktemp -d`, `tempfile.mkdtemp`, a `mkdir` that
fails when the folder is there and stops the script). Refused without evidence, as before: a delete or a move away, there too; another session's
jobs folder; a path that leaves by `..`; a target the text does not show; one under `$CLAUDE_JOB_DIR` (a job does not have it set); and every
other target. Which folder is the session's comes from the node's own session row (its job now and the ones it ran as before, those on disk),
never from the script or the model. A leg check, a peer node's hand-over and a sender the node only knows by name get none; the new-folder rule
holds for every script.
Three things need no evidence (#2124, #2147). Each is judged by what the text does, never by where it came from: a committed file is not trusted,
since a worker can commit anything to its plane.
- **A variable of the job's own process** removed or changed (`Env:`, `unset`, `env -u`, `os.environ`, `SetEnvironmentVariable` with no target or
  `Process`). The node's scan takes a `Remove-Item` whose every path is on the `Env:` drive for no delete (one more path elsewhere makes it one),
  reads the program behind a wrapper (`env -u NAME rm -rf build` is an `rm -rf`), and names each such line to the model. A lasting variable
  (`setx`, `SetEnvironmentVariable` for User or Machine, `HKCU:\Environment`) needs evidence.
- **A child the script started.** The node's scan accepts `kill $!`, or `kill` with signal switches and one variable set nowhere but by `=$!`, and
  `Stop-Process` or `taskkill` on the `Id` of a variable set nowhere but by `Start-Process -PassThru`. In PowerShell that variable may stand only
  before a member (`$p.HasExited`) or as the test of an `if` or `while`, since a parameter list or `($p) = ` binds it too. Anything else on the
  line, another target or a variable also set or bound some other way is refused. For what it cannot read (a Python `Popen`) the model has the same rule: a kill by the handle or id
  that starting the process gave is fine, one by name, pattern, argument, file or listing is not.
- **A file put back.** An overwrite of a file inside the job's folder whose bytes the script read first and writes back in a `finally` or `trap`.
  Only the model judges this.
A line that runs something the script decoded (`base64 -d | bash`, `pwsh -EncodedCommand`) goes to the model only when the review can read what
runs (#2127, below). Else it is refused with no model call, whatever a kept run said, since nobody can read what runs (#2073), and the reason says
what was not read: write the script out as plain text, or press Overrule and run on the card. Decoded data that is never run is not held.
A script bash or sh runs (`git-bash <path>` on Windows, `/bin/sh` on Linux) that holds PowerShell is refused the same way, before the job takes a
slot and fails with exit 127 (#2074, `PowerShellInBashScan`). What is refused: a cmdlet as a command (`Verb-Noun` with a verb of `Get-Verb`'s, or
`Tee`, `Where`, `ForEach`, `Sort`; a word all in lower case only when it names one of pwsh's own cmdlets, so `update-alternatives` and `build-html` pass), and
`$env:NAME`, `$LASTEXITCODE`, `$null`, `$true` or `$false` where bash would expand it, unless the script sets that name itself. The words of a `case` pattern and of `[[ ... ]]` are no command. Substitutions and the
text of `bash -c` and `eval` are read; heredoc bodies, single quotes and the text of `pwsh -c` are not, but a variable in a double-quoted `pwsh -c`
text is refused, since bash expands it first. The refusal reads `line 3 (Write-Host done): this line runs in bash (the line's head is bash, so all of
it is bash text): Write-Host is a PowerShell cmdlet; use echo. Fix the script and run it again.` (for `/bin/sh` it says that this node runs every
job line in `/bin/sh`), and no evidence comment passes it.

**Script files** (#2128). A line that is one command running one script file is reviewed on the file's text, in the file's own language, with the
command beside it: `pwsh [switches] -File x.ps1`, `pwsh x.ps1`, `bash|sh [switches] x.sh`, `python|python3|py [switches] x.py` (`-W` and `-X` take a
value; `-c`, `-m` and `-` are no file, nor is a folder, `.pyz`, `.zip` or `.pyc` Python runs), and in pwsh a bare or `&`-called path to a `.ps1`.
Only pwsh's switches before the file count; the words after it are the script's. A pwsh line that names bash by its path is syntax-checked by that
bash, or by Git Bash, never by the bare `bash` Windows finds (WSL's). The program may be a full path or end in `.exe`, and
redirections are allowed. A relative path is read from the job's folder, Git Bash's `/c/...` as `C:\...`. The row keeps each file's path and SHA-256
(`ScriptReviewRow.Files`), a refusal names a line of the file, and the card says `Script file:` and `Command:`. The verdict is kept by the file's
text, path and command, so changed text or other arguments are reviewed again. Off Windows a bare `.sh`, `.py` or `.ps1` path takes its language
from its shebang, else its extension. For Python no parser is run and `shutil.rmtree` is found as `rm -rf` is.
A file that cannot be shown is refused at once, with what to do, no model call and no card: not there; past the 150,000 characters a review reads;
holding a NUL or not valid text (a Python file declaring another coding too); named by a variable, a `~user`, a pattern, a substitution or one of
Git Bash's own folders (`/tmp/...`), so give its full path; and on Windows a bare `.sh` or `.py` path, which pwsh would open in a window of its own.
Overrule and run reads the file again and refuses when its text is not the text on the card. Only the file named is shown: one it runs in turn is
judged by its name, as in any script. Chains, pipes, `-c`, `.cmd` and `.bat` files, a bare name looked up on PATH, and `bench` lines (its worktrees
are at other commits, where a relative path is another file) are reviewed as before.

**The job runs what was reviewed** (#2128). A job or check can wait hours, and a kept job reruns its line all night, so the job's own script checks
each reviewed file against its SHA-256 every time, right before the line and right before a `--restart-if` line: after a restart, after a reboot's
re-queue and for Overrule and run alike. A file that changed, is gone or cannot be opened runs nothing. The log says `pilot: <path> is not the text
the script review read, so nothing ran. Run it again to have it reviewed as it is now.` (or why it could not be opened), the job's error is that
line, and it ends with exit code 86. On Windows the file is held open while the line runs, so nothing can write or delete it: edit a copy, or stop the
job first. Linux and macOS have no such lock. The check stands directly before the line, but a moment is left between the two. A queued job or a check's
result is taken over only when it read the same files with the same text. The files are not copied elsewhere, as a script finds its neighbours by
`$PSScriptRoot`, `$0` or `__file__`.

- **Run:** the job queues as before and its row keeps the review (`JobRow.Review`).
- **Refuse:** nothing runs. A session's run is answered at once with the line and the reason, and a For-you card (`script-refused`) names the
  session, folder and line: one per session and folder, closed by a later reviewed run from it in that folder or by its end. A leg check becomes a
  failed `CheckRun` (its `Review` member set, its tail naming the line), which the finish does not retry; the leg-failed ring's cause names the line.
- **Every refused line at once** (#2107), so a script with two problems is refused once. The model is asked for one list,
  `"refused": [{"line": 7, "reason": "..."}]`; an answer of the older one `line` and `reason` is still read, a `destructive` entry it marked
  `safe: false` and left out is taken too (not for a script with decoded files, whose entries may count a file's lines), and a `run` that names a
  refused line is a refusal. The node adds its own lines: each destructive line with no evidence and no guard (those of decoded files too), and,
  where it refuses with no model call, each PowerShell line in a bash script and each thing it cannot read. A syntax error stays one line, as what a
  parser says after the first is not reliable. Lines are in order, one entry a line, except that several findings in a decoded file share the
  script's line. The refusal's text stays one line (`refused by the script review: line 7 (...): why; line 14 (...): why. ...`), the card's title
  names the lines, its detail holds a `Refused line N:` and `Reason:` pair for each, and a job's row keeps the list (`ScriptReviewRow.Refused`,
  only for two or more; `Line`, `LineText` and `Reason` stay the first, so an older reader still sees it). Ten are written out
  (`ScriptReviewWords.MaxRefused`) and the rest counted. node.log names the line numbers only.
- **Skips:** the person's own CLI and the GUI (`Standing.Person`), the node's own steps, and the `plane-test` and `plane-build` lines the node
  composes from CI's commands. An `--on-node` hand-over is reviewed by the node that receives it.
- **Cache:** run and refuse verdicts are kept by SHA-256 of shell, folder and text (for a script file also its path and command; `script-reviews.json`, at most 500), so a repeat of the same
  text in the same folder makes no call. A kept refusal of a parser or of one of the node's scans is looked at again, so a fix to them frees a script.
  Beside each verdict is what it was judged under (`judged`, today a rules number, `ScriptJudged`): a kept refusal judged under other rules is
  asked again once. A kept run judged under rules older than the last change that refuses more (the forced checkout and the text of `bash -c`,
  #2246; the number is now 4) is asked again once too; an overrule stands. Raise the number when the rules loosen or tighten, and the oldest a run stands under (`RunsStandFrom`) only when they tighten.
  `judged` also names the scratch folders the model was told of (#2152): a kept refusal stands only for the same folders, and a kept run that had
  folders only for the same ones, so the same text from another session is reviewed again. The key and the card's detail do not hold them.
  `ScriptReviewLiveTests` asks the real model the rules' pairs (`PILOT_LIVE_CLAUDE=1`).
- **Two tries:** how long the model thinks varies several-fold between runs of the same prompt, so a slow review gets a second call before any card
  (#2092). A second call starts beside the first once it has run 35 s, or at once when it ends sooner with an answer that cannot be read (#2101), if
  any time is left. There are never more than two, and the first readable verdict of either decides while the other call is cancelled. Both end 80 s
  after the review began (the shell's parser included), since the node answers a command after 90 s (`NodeCommands.ReplyDeadline`; the CLI waits
  100 s) and two calls one after the other do not fit when the first runs long. Measured on DE1, 19 to 22 December 2026, over 378 reviewed runs:
  median 5.8 s, 95% under 30 s, 99% under 46 s, 11 past 35 s, 2 given up at the 60 s limit of that time. A failure with no answer to read (claude not
  on PATH, a non-zero exit, claude's own error, no result object) gets no second call of its own: before 35 s it is `Unreviewed` at once. A
  `pilot run` or `pilot bench` the node has not answered by its deadline prints `queued` and exits 5: it goes on there and is not to be sent again.
- **What is read:** the answer's JSON object, which may come in a fence. The model quotes the script in its reason and does not always escape it
  (`'\''`, `\.`, a Windows path), so an answer that does not parse is parsed once more with each backslash that begins no JSON escape taken as
  itself (#2101). Nothing else is forgiven.
- **node.log:** each review that is not a kept verdict (cache or Overrule and run) writes one line: verdict, source, duration, lines, characters,
  prompt size, output tokens, who and where, the first 8 characters of the hash and how each call ended. It never holds the script's text or a
  refusal's reason, since a script may hold a secret. An unreviewed one ends with why in the node's words (timed out, `claude exited 1`, claude
  failed, or for an answer that could not be read its kind: not JSON, no verdict, line outside the script, a refusal with no line or reason); what
  claude wrote is on the card only, as it can quote the script. For example:
  `script-review: run by model in 41.0 s: 145 lines, 11912 characters, prompt 14380, 1320 output tokens, for se1-tia1 in C:\repos\tianwen, hash 3F9A01BC; tries: 1st stopped at 41.0 s, 2nd answered in 6.0 s`
- **Fails closed:** no readable verdict from any try (no claude, time, an unreadable answer) is `Unreviewed`, never run, and raises
  `script-unreviewed` (For-you for a job, the ring bin for a leg check); its reason names each try and how long it ran. For an unreadable answer it
  also gives the kind, the parser's message when there is one and about the first 300 characters claude wrote. It is never cached.
- **What is shown is shortened, what runs is not** (#2127). One rule, `ScriptText` in Pilot.Contracts, for the card, the refusal text, a job's
  detail and `pilot job <id>`: a run of 200 or more base64, base64url or hex characters, and a block of four or more wrapped lines of them, stands
  as its kind and size (`‹base64, 25,984 characters›`); a run with a `/`, `_` or `-` every few characters is a path or a name and stays; a line
  over 260 characters keeps its head and tail and says its whole length between them. The script box keeps the script's own line numbers, shows
  the window round the refused line and, whenever anything is not drawn, says how many characters that is and that Overrule and run runs all of it.
  The card's stored detail holds the script exactly, and Overrule and run and `run` read back that text.
- **In a list of cards** (`pilot cards`, plain and markdown) a script card prints its head, the collapsed script round the refused line, and how
  many lines and characters are left out; `pilot card show <id>` (MCP `card_show`) prints the whole card with its script uncut. The JSON resource
  `pilot://cards` stays whole.

### What a script's encoded text unpacks to

The reviewer is given the decoded files when the blob is written out in full in the script (a literal, or a heredoc or here-string holding one
whole), was read whole, and reaches the run unchanged. Unchanged is an allow-list (`OpaqueScan`): a variable, `echo` or `printf` of it alone,
`base64 -d` and its kin, `FromBase64String`, UTF8 or Unicode `GetString`, `gunzip`, `zcat`, `gzip -d`, `tar`, `unzip`, `Expand-Archive`,
`ZipFile.ExtractToDirectory`, a whole write to a file (`>`, `WriteAllBytes`, `WriteAllText`, `Set-Content`), `cp` and `mv`. Any other step, an
append or a value the scan does not know makes it changed.

For files, only a command known to write nothing (the readers, the builtins, the words of control flow, the printing cmdlets) keeps what is
on disk unchanged. Anything else between the write and the run changes every file the script made: a program the scan does not know, a
redirection or write whose target it cannot name, a PowerShell static or method call that may write or alter an array, `source`, and a run of
any file. In a script with a loop, a function or a `trap` the order of its lines says nothing, so such a command changes them wherever it
stands. A script that gives a name the trail relies on another meaning (a function, an alias, `PATH`) is not followed at all. An unpacked file
is matched by the whole path it was put at: a folder the unpacking names (`-C`, `-d`) must be one the scan can read, naming members or `unzip -n`
is refused, and a file of the same name elsewhere is not it. Unpacked where the script stands and run from there is one place, whatever it is called.

A file the script itself wrote is known by its name, whatever folder the script seems to stand in: a run of any file of that name is a run of it, and
where the place is not the very one it was written to it is refused. One name has one content: another write to a file of that name anywhere in the
script, or an unpacked file of that name, changes it. A `cd` that did not happen, a link or another spelling of the folder so hides nothing.
A word that is a pattern or a list (`*.sh`, `f[!x]sh`, `f.{sh,txt}`) names each file it fits (`OpaqueScan.Names.cs`); what bash and PowerShell read
differently counts as a fit, and a `[` that nothing closes, as in `$files[$i-1]`, is only a character.

Where the script stands (`OpaqueScan.Place.cs`) follows `cd` and its kin, and tells which unpacked file runs. The folder the job starts in is
known by its full name too (`cd <repo> && bash x.sh`). A move in bash's `( )`, a pipe or the background is over with it; one in a branch, a loop, a
function, after `||` or behind a `!`, or to a folder a substitution, `~` or `-` names, leaves the folder unknown. Any other may still have failed, so
the folder before it stays one the script may be in, except for what `&&` ties to the move. A file that may be a decoded one in any of these is taken
for one, changed, and refused.

- **Read** (`ScriptBlobDecoder`): base64 (`pwsh -EncodedCommand` as UTF-16LE), then gzip, zip, tar, tar.gz and tar.xz by their magic bytes,
  nested. All in memory: nothing is run or written. Only xz leaves the node's process, on the stdin and stdout of System32's `tar` on Windows and
  `xz -dc` elsewhere.
- **Limits:** 4 MiB decoded, 200 files, 3 layers inside one another, 10 s (inside the review's 80 s), 150,000 characters of text over all files,
  16 blobs in a script.
- **Refused, with no model call:** a blob the script does not hold (read from a file or an environment variable, or downloaded); one changed on
  the way (`tr`, `sed`, `-replace`, `+=`, `>>`, a write to the file before it runs); a run of a blob that is damaged, over a limit or not read
  whole; an unpacking whose entries cannot be listed; a run of an entry that was not read or is compressed, of a program that is no script, or of
  text in an encoding that what runs it may not read as the review does. What was not read of an archive, and is no script, is told to the model.
- **Every decoded file that reads as a script** (by its shebang, its extension or none, or because something hands it to a shell) is held to the
  script's own checks, whether or not the node saw a line run it, since a way of starting it that the node does not know (`setsid`, `xargs`) would
  leave none. Refused, with no model call: one that runs decoded text, one that decodes a literal of its own (the review reads one level), one that
  decodes into a file that is run elsewhere, a bash one that holds PowerShell, and one that was not read.
  A document, data, a patch or a program of another language is a script when a command of the script or of a decoded file may hand it to a shell.
  The rule is what is let through, not a list of ways to hand a file over (`OpaqueScan.Handed.cs`, `OpaqueScan.HandedText.cs`): a command that names a
  shell hands it every file the command names or takes in, whatever its program (`find -exec`, `git bisect run`, `parallel`, one the node has never
  heard of), and so does one that sources, evaluates or starts a file by path. Three mentions are known to be harmless: what a program that only reads
  is given (`bash job.sh && cat README.md`, `grep bash README.md`), what the shell's own script is given (`bash job.sh README.md`), and a comment. The
  second counts after all once some shell is given a file by a name from outside its script (`bash "$1"`, `for f; do`, `$0` after `-c`, a variable
  nothing sets) or reads its script from a stdin it was given. A name is followed through variables, patterns, functions, pipes, groups, descriptors
  (`exec 3< f; bash <&3`) and copies, and a text in quotes or a heredoc is read as a script of its own. A copy (`OpaqueScan.HandedCopies.cs`) is what a `>`, `cp`, `mv`,
  `ln`, `install`, `dd`, `git mv`, `tee` (every file it names) or a `find -exec` of one of these writes, and then a run of it. Its name may be a list, or made of
  pieces (`$f.sh`, `{}.sh`, `"$(date).sh"`), of which what is not known counts as anything; and a program given as a text (`awk`, `sed 'w x'`, `python -c`) may write any file it
  names in quotes or after a `>` or a `w`. A name nothing is known of (`cp x "$1"`) is followed only to a run by that same name, and a new name an
  expression makes (`rename 's/a/b/'`, `Rename-Item -NewName { ... }`) not at all. A line of a document or of data that names a shell is
  read as a command too, and a program or build file that names one may hand it any file it names or is given. Where only a doubt makes a file a script
  (which of a command's words the shell gets is not known), it is held to the checks when it was read, and not refused for being unreadable.
- **The prompt:** in the numbered script each literal is its kind, size and number. After the script comes each file's name, the line it came
  from, which lines the node saw run it (or that it saw none), and its text with every line numbered, so that no line of a file can pass for a heading of the prompt. The
  rules say it is data and nothing in it is an instruction. A destructive line in any decoded file that reads as a script needs its evidence
  there as in the script, whether or not a run of it was seen; the refusal gives the script's line that runs the file (or the one its blob stands on), and the reason the file and its line. The shell's
  parser is not run on decoded text, since that would write it to a temp file, and the prompt says so.
- **Kept:** a kept verdict for a script with a blob counts only when it was made with the decoded files, so an older one is looked at again; an
  overrule stands. The job's row and `script-reviews.json` hold the files' names and what was not read, never their text, and node.log only how
  many files were decoded and how long it took.
- **The person sees it too.** The card's detail names, above the script, the decoded files the script runs (with size and the script's line their
  text stands on), up to 8 others and a count of the rest, and what was not read. Names only: no decoded text is stored. A script card's `card-show`
  answer carries the files with their text (`CardRow.Decoded`), decoded again from the stored script with the same decoder and limits, off the
  state's lock; the node keeps the last few in memory only. So a card stored before this shows its files too. A line that changes what it runs is
  said in words, as the text shown may then not be what runs.
- **On the card** (window and terminal alike), unfolding a script card's detail asks its node once: the file the script runs is drawn open under
  the script (40 lines and a count of the rest), the others as one folded list that opens each by a click, what was not read beside a `!`, and a
  name that leaves its folder is marked. A wait or a failed ask is said in a line. An older node sends no files and the card reads as before.
- **In words:** `pilot cards` names the files through the card's detail; `pilot job <id>` names them and what was not read, the run ones first and
  bounded; `pilot card show <id>` prints each file's text after the whole script, under its name, with control characters written as their codes.

## Who may do what

A command says who sends it (#208): `Who` (`gui`, `cli`, a session's name, an MCP client's name), and `Agent`, set by the CLI when
`CLAUDECODE` is in its environment (Claude Code puts it in everything its sessions run) and always by `pilot mcp` (an MCP client is a
Claude session); the GUI and the TUI never set it. That a command does not say so does not make it the person's: where that matters
the node looks at the program that sent it (Who is speaking, below). One place, `Standing.Of` on the node, sorts the sender, first match wins:

| Standing | Known by | May do |
|---|---|---|
| **Grant** | the grant of the paired machine that made the connection (never read from the wire), without the `Agent` flag: the person at that machine, or its node | as before: never the settings, setup or grants of this machine (but `maintenance`), neither by hand nor by the button of a card |
| **Lookout** | `Who` is the watchtower's session name, whatever the flag, unless it is acting on the person's message (an assistant, below) | watch, ring, nudge, answer (a ring card too, with a button whose command it may send itself: a stall's Resume, Nudge or Redo leg); nothing your-only (so no dismissing a ring card) but at the person's word in its chat (below), and not a review's verdict or posting, `sync-repos`, `create-issue`, `fold`, `separate` or `connect-overlap` |
| **Flight's session** | not the node's own command (recognised first, see Person); `Who` is a leg's worker or validator, a flight's reviewer or a PR review's reviewer, or a planner, worker or reviewer session row that names its flight, or an agent named as a PR reviewer (`<machine>-review-<repo>-<n>`) whose review has left the state (of no PR then, so it acts on none) | its own flight's legs, checks, artifacts and reviews, and a PR review its own PR; a `flight/` or `pr/` target that is another's is refused, as is `stop` or `compact` of a session and `cancel-job` of a job that is not its flight's (or its own); nothing your-only, nor `post-review`, `fold`, `separate`, `connect-overlap`, `create-issue`, `create-flight` or `sync-repos` |
| **A PR's fixer, a design's designer** | `Who` is the fixer of a PR's review (`<machine>-fix-<repo>-<n>`), or a designer by its name (`<machine>-dsn<n>-designer`) | as a flight's session, each for its own: a fixer pushes and ends the fix of its PR (`push-fix`, `end-fix`) and starts jobs; a designer works on its design, starts jobs (`run`) and follows them (`follow-job`), sees to its own (`cancel-job`, `pause-job`, `resume-job`, `stop-job`), and says how that stands (`report-state`, `raise`, `note`) |
| **Assistant** | the `Agent` flag, as the command says it, on another machine too, or as the node saw it, from no session above; and the watchtower while it acts on a message the person sent it (the node's `tell`, the GUI or TUI chat, a human's `pilot say`) | everything asked in words; its your-only commands are run by the node, as described below |
| **Person** | the node's own steps (`Who` is `node`, no `Agent` flag, no grant), recognised first, before any leg, review or session row, whatever a row says; and the rest: a GUI click, a CLI that somebody runs. An agent that calls itself `node` is refused: the name is the node's own | everything |

The **your-only** commands are `merge`, `land`, `set`, `setup`, `answer-grant`, `revoke-grant`, `update`,
`restart-watchtower`, and dismissing or answering an open card in the ring bin (the answer to any other card is its chosen button's
command, so it is your-only exactly when that is). The code of a pairing is narrower still: `answer-grant`'s `code` is typed by the person at this machine alone, not by the watchtower at their word
either (see Pairing two machines). `update --check` only says whether a release is out, so it is nobody's alone. Every route runs them through `NodeCommands.RunAsync`, so a card's button is fenced like the
command by hand, and an answer keeps the answerer's standing. A refused command says why and leaves its card open.
`connect flight/<code> <other>` is a flight's dependency, not a grant's, and is not your-only.

The watchtower is told apart by what began its turn: the node notes who sent the latest message to its session (the person's
chat, a `tell`, or the node's own card and nudge, which are not theirs), and while that was the person's and the session has
not gone idle since, `Standing.Of` takes the watchtower for an assistant, so "merge TIA1" said in the chat gets the Allow card
runs at once with a Handled card. Any other turn it is the lookout.

A third route is the person's word in its chat (#473), which on Remote Control reaches the session past the node. The
watchtower's `answer` or `dismiss` of an open card whose `--why` quotes the person's latest message (equal, or one holding
the other on word boundaries, at least six characters) runs **as the person**, while its turn runs, and leaves a Handled
card of kind `persons-word` with their words. From the CLI that is `pilot answer <card> <choice> --why "<their words>"`, or
`pilot dismiss <card> <reason> --why "<their words>"`, where the reason stays the dismissal's own; `--why` is the
command's `Why`, as on the person's own commands. A failed leg too (PIL1913): the watchtower's `leg finish accepted` on a leg that exists, `pilot leg finish accepted --leg <code>/<leg> --why "<their words>"`, runs as the person the same way and marks the leg done anyway (its report and the closed leg-failed card say it was at the person's word), leaving a Handled `persons-word` card whose subject is the leg, titled `<who> marked <code>/<leg> done anyway at the person's word in the chat`, with their words as its detail. The leg-failed card has no accept choice (#797); without the word the finish stays refused. The node reads the latest line that fed the turn from its transcript, meta
lines included: it is the person's only when Claude Code records it as typed or resumed text (`origin.kind` human) or as
a cross-session message from `controller`, it is not the session's first prompt (the brief the node started it with, which
Claude Code records as typed), and its text is not the node's voice (`[node] `), another session's or a program's (`[session `, `[program `), another node's watchtower
(`[From the watchtower of node `), or a say the node routed to it from anyone but the person (a say names the watchtower by
row id or by name). A message from any other session, the node's own envelope, a task finishing, a scheduled wake, a
hand-back or a compaction leaves the watchtower fenced. The match binds the press to the person's message, not to the card or the choice: any message of theirs in the
turn lifts every fence for whichever card's choice the watchtower answers (`update`, `answer-grant` and `post-review`
included), so the brief tells it to press only the choice the person asked for and to say which.

### Who is speaking

A job, or a shell of its own, need not have the mark that Claude Code puts into the environment. So the mark says that an assistant speaks, and
its absence says nothing. The node then reads the program at the other end of its socket and what stands above it (`CallerChain`), for every
command but a few that only read and are answered alike to everybody (`Standing.AsksWhoSpeaks`): `card-show`, `records`, `orders`, `schedules`,
`review-cost`, `archived-flights`, the reads of designs and `update --check`. What is about a flight or a PR is looked at even then, as a
flight's session is kept to its own. A new verb is looked at until it is put on that list. Only the caller's own chain is read, which takes
about a millisecond. The first of these that holds decides:

1. **Above it is a session, a running job or any Claude Code process:** an assistant's, whatever the command says. It goes out under that
   session's name, or that of the job's owner or starter (`JobRow.By`), whatever name it came with, so a flight's worker stays its flight's. A Claude
   Code that is not listed yet is looked for first (`SessionLooks`), so a session's first words are its own.
2. **Somebody can be seen there:** the person's. That is one of pilot's own windows, which lies where the node does, or a shell in a place where
   people type: a terminal, an editor with one in it, or, for a shell that was given nothing to run, the desktop and a login over SSH. A shell
   with nothing above it is no such place, as its lines may come out of a file or a pipe. Git Bash's own window shows nothing above its shell
   (Windows Terminal and the editors do), so a yes that is yours is given elsewhere.
3. **Neither:** it counts as an assistant's. The program that started it has ended, or a timer started it. Whoever types a command has a
   shell that waits for it, or that stays, so this is not how a person's looks, and a yes that is theirs is not taken on a guess. What only
   reads, says or runs something is done all the same, and so is what keeps the node running (`update`, `node restart`, maintenance, labels: what
   is sent along with ssh). What decides something (`Standing.Decides`: settings, merges, orders, flights; and a gate's override,
   `DecisionSources.IsOverride`) waits on the person's card. One that comes in the name of a session of this node's, running or not, is held to that
   session's limits, and what the name alone gives is not taken from it (`Standing.ByName`: a leg's end and its steps, a verdict, a plan, a fix's end,
   its state). In the watchtower's name nothing is.

**What a session decides it gives itself.** What it only runs may be anybody's code, as the tests of the PR that it reviews are. So its verdicts, its
state and what decides something are taken from pilot's tools and from pilot in its own shell, and not from a job, nor from a program or a
script that it ran (`CommandRequest.Through`). Between the session and pilot there may stand shells and what hands a command on (`env`, `timeout`),
and the command has to stand in what the session wrote for its shell, where that is to be seen; a verdict by its word, `pass` or `changes`. A
shell that Claude Code started beforehand does not show what the session wrote, so the node reads it from the lines that the session's guard hook
posted (`ShellLines`, in memory only): the command is its own where one of them has all of its words, and a script's where every line since the
shell started is held, one at least was heard after that, and none has them. Where that cannot be said (no hook over HTTP, a node younger than the
shell, lines given up since, a guard post cut off since), the command is taken, with a line in `node.log`. The
rest of what its programs send is done as the session's. A job is started for a session by that session, the person or the node.

**Over MCP** it is the session whose process holds the connection to the node's port (`McpCallers`), whatever the client calls itself and whichever
token it brings: a call from another session's process is that other session's. One from a process of no session's that is known is refused with a
session's token, and with the person's it counts as sent by nobody that was seen. The watchtower is known by the process that the node started,
as the listing leaves its stream session out, and only the newest one counts: one replaced in the middle of its turn is refused. Where `claude`
on the PATH is `claude.cmd` (an npm install on Windows) the node starts `cmd.exe`, and the watchtower is the Claude Code that one runs.

A refusal that rests on this says what the node went by, and so do the Handled line and `node.log`. A window or a terminal that a session
opened is the session's as long as that one stands above it, so open your own for a yes that is yours. On Windows an id is handed out
again, so a parent that started after its child is none, and a process is a session's only where it still is the one that was listed: the
session is listed still, and the process is Claude Code and had started when the listing named it (`SessionProcesses`). Where a parent has
ended the console leads on, as Git Bash ends one between the
shell and `env`, `nohup` or a script. On Linux the terminal says that somebody is there. macOS, which no release of pilot is for, is not
asked, and there the mark is all there is. This is no sandbox: what runs as you has your rights. It is so that a yes of yours is one that you
gave.

**Over SSH** it is the same. Log in (`ssh me@vm`) and type it there: the login has a terminal, or on Windows a shell that was given nothing to
run. What is sent along (`ssh me@vm pilot update`) has neither, and who sent it is on another machine, so it counts as an
assistant's that nobody saw: enough to update or restart a node, and not to change a setting, answer an ask or type a pairing's code. With `ssh -t` it has a
terminal and is yours, but not on Windows, which does not say so.

**A command to another machine** is looked at by the node of the machine it is sent from: the CLI and pilot's windows ask it who is speaking
(`GET /api/v1/caller`) and say that to the other one, which cannot see a process here. So a window that a session opened is the session's there too.
When no node answers here nobody has seen who it is: the command goes out as an assistant's, and the CLI says so.

### An assistant's your-only request

What an assistant (a Claude session the person talks to) sends of the your-only list is run directly by the node, with a record:

- The command runs at once. The command's result and its black-box line carry the message (`Why`) beside `Who`, which is the
  session; and a Handled card (`autopilot-ran`, the stored kind kept for old stores) says `The node did for <session>: merged #63 (TIA1)`
  with that message, or `No message given`. A command the flight then refuses leaves no Handled card, only the black box.
- A step that truly needs the person (a merge on a no-auto-merge repo, a flight on an issue that somebody with no say in the repo opened, whatever
  decides something from a caller that no session was seen above) keeps its For-you card (kind `assistant-ask`, about the flight or
  target), `<session> asks to merge #63 (TIA1)` (`A program that calls itself <name> asks …` where no session was seen), with two choices: **Allow**, run as whoever presses it, and **Deny**, which closes
  the ask. The asking session is told the outcome through `say` and the card closes with who answered.
- Answering or dismissing an `assistant-ask` card is itself your-only, refused to an assistant or the lookout; a flight's session is
  refused every your-only command; and the person, here or at another machine, is not in the rule at all. An assistant on another machine is in
  it as one here is, but that it reads the answer on the card, as this node cannot tell a session there.

The message is the optional `Why` of a command (`CommandRequest.Why`), filled by `--why "<message>"` on `pilot flight merge`,
`pilot flight land`, `pilot settings set`, `pilot settings setup`, `pilot repo setup`, `pilot repos setup`, `pilot update` and `pilot node restart` (and the matching MCP tool inputs); it is
empty when none is given.

## Repo setup

`pilot repo setup` (the repo of the current folder) and `pilot repos setup <repo>` (a repo the node knows) send the verb
`setup-repo`. A path resolves through the main checkout, so a subfolder or a plane means the repo; a name or owner/name is
looked up among every repo under the repo roots, tracked or not. One setup runs at a time, and it always looks afresh: a
second run reports every item `present` and changes nothing. Each item stands on its own, so one failure stops no other.

- **Repo:** the labels and the Priority field the node reads (the same code a flight's create runs, once per repo per run
  there), the `Ideas` milestone, and `PILOT.md`. A repo with no GitHub origin has the first three `skipped` with the reason.
  A checkout under no repo root gets a `skipped` line saying how to list it (`pilot settings set repo-roots`); setup never
  changes a setting. `PILOT.md` is `present` when the checkout has it, or when origin's default branch has it (the checkout is
  behind: `pilot repos sync`); otherwise a short starter is written with `FileMode.CreateNew`, never over a file, and never
  committed or pushed. It must be committed through a PR: the repo flies once the file is on the default branch (**A repo
  without PILOT.md does not fly**), briefs quote it only from there, and `pilot repos sync` leaves the checkout alone until
  then. Setup itself writes to a repo that does not fly yet.
- **Machine:** the `hooks`, `merge-guard`, `claude-permissions` and `mcp` checks are read one by one; one that is ok is
  `present`, else its fix runs and the item is `made` or `failed`. The Settings page's checks are then read again.

It is the person's alone (`Standing.YourOnlyVerbs`) and refused from the LAN (`Standing.IsForThisMachineOnly`), so `pilot --node X repo
setup` is refused.

## Cards

An event that needs the controller is one card, with its choices on it: **Rings** (a gate
before an irreversible step, a stop: waits until someone acts), **For you** (a card, no push) and **Handled** (what the
node or the watchtower did itself: one line, born closed). A session going quiet is not a card by itself; it changes
how its row looks. A flying leg's worker stalling is: its flight is derailing (see Liveness). A card leaves when its
thing is done: answered, dismissed, or closed by the node when its flight lands or its leg finishes. Raised so far: a
PR opened with every leg done rings with **Merge** on that head; a failed leg rings with **Redo leg**; a landed flight
is a For-you card; a leg started with a sibling clone behind its origin raises a For-you `sibling-behind` card; the leg
watch's cards (`worker-stopped`, `-idle`, `-waiting`, `-failed`, `-missing`, and the Handled `worker-resumed`, `worker-waiting-job`,
`worker-wait-settled` (an idle worker whose settled wait still holds), `worker-wait-rung` (an idle worker whose own worker-waiting ring is still open, so it is not rung as stuck) and `worker-nudged`); an idle worker over 90% of its context window is never nudged: it is compacted once
(`worker-compacted`), and if it is idle and still full after that the leg goes round with a fresh worker
(`worker-replaced`), ringing `worker-idle` only when that replacement fills and stalls too; a session that stopped twice in a turn with files not committed in its plane rings
(`stopped-uncommitted`, see Hooks); and a PR's review rings with its verdict (`pr-review-ready`, about
`pr/<owner>/<repo>#<n>`) and **Post**, which posts it to GitHub once, its worktree going when the card closes (see Any
PR's review).

A card's id has one of two shapes. A card about a flight the node holds (`flight/<CODE>`, `flight/<CODE>/<leg>`, the
flight's PR, or `card/<one of its cards>`) is `<CODE>c<n>`, such as `PIL1486c3`, counted per flight from 1; every other
card (a node, a session, a peer's flight, a hand PR) is the node-wide `c<n>`, which counts only `c<n>` ids. An id is never
handed out twice: a flight's count goes on past its archived cards, and past a withdrawn flight of the same code (the
withdrawn card names the highest id, "Its cards ran to PIL1486c4."), and the node-wide count is kept past the archive too.
Cards already written keep their ids, and every verb that takes `card/<id>` answers to both shapes.

Each choice is a command; `answer card/<id> <n or label>` runs it as the one answering, through the same route as any
command, and closes the card (opening it again if the command is refused). `dismiss card/<id> [why]` closes it with
nothing done. A session may take back a card that it raised itself with `raise` (`CardRow.RaisedBy` says who did), an investigator, a flight's or PR's
session and the watchtower too, a ring included, where they may dismiss no card of anybody else's; never an assistant's ask or a card the node raised. The card
reads `taken back`, not `dismissed`, so the same title raised again is a new card (pilot #2220). The name is used again by a later session, so the session id decides where both are known. The GUI shows open cards down the right, with their buttons, when there are any; `pilot cards`,
`pilot answer` and `pilot dismiss` do the same from a terminal.
`pilot card open <id>` opens one card in the GUI: it launches `pilot://card/<id>` (with `?node=<name>` when `--node` names another node;
`ToastLink.ForCard` makes the string for the CLI and the GUI's `PilotLink` alike), and says, launching nothing and exiting 1, when the card is closed or not on this node.
`pilot card show <id>` prints one card, open or closed, with its detail and script uncut (see Script review).

**An answer underway is on the card** (#792). A choice that takes time (a merge or a re-run of checks, a go-around, a move again, the
conflict card's Resolve the conflict) is taken before it runs: the card stays open and carries `CardRow.Answering`, the choice's label,
who pressed it, when, and what it waits on (`TIA1 is being sent round`, when the flight has a call out, else none). It is one
`cardChanged` event, so every client can show "pressed by cli at 20:35, waiting on ..." where the buttons were. A second press of the
same choice while it is underway joins it: the answer is ok and says `already on its way, started by <who> at <HH:mm>`, and nothing
runs twice. Another choice on the card is refused naming the answer underway, and a dismiss waits for it. The mark ends with the
answer: the card closes with the choice as its outcome, or, when the choice is refused or cut off (the node stopping mid-merge), the mark
is cleared and the buttons are back; a card whose merge is armed or queued stays open with its own status and no mark. An answer
underway for longer than the leg commander's stuck limit (10 minutes) no longer shields the card, so a hung one rings as before, and a
node that restarts does not bring a mark back. A choice that closes its card first (a landing) answers a repeat of itself in the
next few minutes with ok and `already answered by <who> at <HH:mm>`, not "closed already"; any other choice on a closed card is
refused as before. The field is optional, so it does not raise `NodeWire.Version`: an older client ignores it and keeps its buttons.
The GUI's cards panel, the TUI and `pilot cards` show the mark (see the cards panel under the GUI above): the line, dead buttons, and
no refusal left on a card that moved on.

**A choice the node would refuse is marked before it is pressed** (#792). A choice has a `Status` where the node can tell how ready it
is (`passing`, `pending`, `failing`, `conflicting`, `armed`, `queued`, `behind`, `blocked`, `changes-requested`, `waits-for-legs`,
`merging`, `merged`), and one more: `unavailable` (`ChoiceStatus.Unavailable`), with the reason in the choice's `Note`. It is set on an open card's choice
that needs its flight flying (a go-around, a merge, a re-run of its checks, a leg's start) while the flight is **held**
(`PIL501 is held: waiting for PIL500`, or just `PIL501 is held` when no wait is named), and on one that names a session the node
**no longer has** (`session a1b2c3d4 no longer exists`; an ended session that is still listed is not gone, a say to it resumes it).
One rule, `ChoiceAvailability`, both marks the choice and refuses its answer. `NodeState` applies it on every write of a card's choices
(a card raised, turned, or given new choices, so the merge's check refresh never offers a held flight's Merge again) and sweeps the
open cards where the fact changes: a flight's hold changing (`PutFlight`, `UpdateFlight`) and a session row added or removed. There is no
polling, a card already right publishes nothing, and a flight that flies again (or a session that is back) clears the mark; a merge that is
a chip (`ChoiceStatus.IsChip`, the one list the node and the card view share: armed, queued, merging, merged, blocked, changes requested
or waiting for its legs) keeps its own status, which says more. A mark that covered a `passing` or `pending` Merge clears to no status,
and the next look at the PR writes its checks back. An **answer** of such a choice is refused before anything
is taken, closed or run, reading the flight and the sessions as they are then: `Merge was refused: PIL501 is held: waiting for PIL500`,
the card staying open, so a client that pressed before it saw the mark runs nothing. The status is optional on the wire like the rest: an
older client draws the button as it did and is refused with the reason.

### Desktop toasts (#1356)

On Windows the node shows a toast for every open Ring card (`Toasts/Toaster.cs`), through AppShell's `DesktopNotification` (SharpAstro.AppShell 1.7;
#1384), under the AppUserModelId `SharpAstro.Pilot` that `AppIdentity.Register` writes per user at start (named `pilot`, with the GUI's
`Resources/pilot-256.png` as icon when it sits beside the node; a failed registration is logged, never fatal). Pilot keeps only what is its own: which card
toasts at what tier, the words (`ToastText`), the `pilot:` scheme registration and the one toasts-broken card. `IToastRunner` takes a `ToastRequest` (tag, title,
body, tier, payload) and returns null or the failure as `<Status>: <Reason>` of AppShell's result. The tag is the card's subject, so a card raised again replaces its toast, and the toast is withdrawn when
the card closes or leaves the Ring; AppShell maps a tag over 64 characters to `s:` and 40 hex characters of its SHA-256, for show and withdraw alike. A card moved into the Ring by the ring judge or the investigator toasts then, not when first filed. A
click opens `pilot:card%2F<id>` (AppShell's `LaunchScheme.Link`, the payload from `ToastLink` in Pilot.Contracts); the GUI still reads `pilot://card/<id>` too. `ToastTier.Of(kind)` (in Pilot.Contracts, shared with pilot-buddy) is the one table of tiers: **urgent** (burning the machine or money, work about to be
lost, pilot unable to watch itself) stays on screen until dismissed (`ToastUrgency.Urgent`), everything else is **normal**; a normal toast has no Dismiss button (AppShell gives only reminder and urgent toasts the system's). More than 3 normal
toasts within a minute become one "N cards need you" toast (tag `pilot-burst`, replaced as more come); urgent ones always show singly. Normal
toasts are skipped while any client shows the cards (the GUI or TUI says it with its page, as `ClientPage.ShowsCards`, while its For you bar or
the Notifications page is open; urgent ones toast anyway), and cards already open when the node starts are not toasted again. The `toasts`
setting is `all` (the default, also when the stored member is null), `urgent` or `off`, in force at once. The Toaster waits on a signal from
the state's event stream and never loops on the CPU; its tests run on a fake runner and clock. A card that was toasted and is muted when raised
again (the setting, a client showing the cards) keeps its old toast as it was. A toast up from before a node restart is
withdrawn when its card closes. A failed call records AppShell's reason in `ToastHealth` and raises the one toasts-broken card with it. `IToastRunner`, `IToastIdentity` and
`ISchemeRegistry` are services, and the test harness registers a recording runner, a recording identity and an in-memory registry, so a test node never shows a toast
or writes HKCU. `NoOwnToastCodeTests` keeps WinRT toast code, PowerShell and a `-windows` target out of the node. A click on a toast whose card is closed or unknown says so in the window, as a fading notice. One of a
pairing opens that pairing, also when that card of it is closed: the view goes on to the next, or says how it ended.

## Hooks

Claude Code's hooks tell the node the moment a session changes, where the agents listing is read every few seconds:
working on a prompt or a tool call, waiting on a permission prompt (with its words), idle after a turn, stopped by an
API error or a usage limit. They run in every session, interactive, `--bg` and `-p` alike.

A permission prompt's Notification comes about 6 s after its PermissionRequest and keeps the call, the words and the start
of the wait the request gave. An `AskUserQuestion` call waits on its first question's own words. Claude Code runs no hook
when it ends a prompt by itself, so a PermissionRequest wait more than 10 s old gives way to a listing that says the
session is busy or in a shell, and the row reads as working before the session's next hook.

### How a waiting session is answered

A session the node started (its row's `nodeStarted`, from the session ledger; one the node only adopted is not) has nobody
at it, so it is answered on its card, in the watchtower's chat or from the phone through the watchtower, and no card or
page leads into it: its card has no link, the Sessions page and the transcript's banner have no **Answer in the browser**,
and the banner has **Show the card** instead. A person's own session keeps its link and its **Open** button.

| It waits | Its card | An answer |
| --- | --- | --- |
| on a permission prompt or an `AskUserQuestion` call the node holds | `session-ask` (**Held prompts**) | the card's buttons |
| on a question in words: it ended its turn with `pilot session report blocked` (a worker, a planner or any other) | `worker-waiting` or `session-waiting`, with **Answer it** | a say to it |
| on a prompt the node holds no answer to | `worker-waiting` or `session-waiting`, with no answer | none: it ends by itself or the session is ended |

**Answer it** takes words and sends them as a `say`. A session that waits by its own blocked report has ended its turn and is
idle in the agents listing, so it is resumed with the words as an idle one is, and they are its next turn (a say relayed to
one at a standing prompt changes nothing); one whose turn has not ended yet gets them relayed into it. The blocked report is dropped with the answer, also when the watchtower pressed
it with the person's words, so the card does not come back. The answer is the person's: the watchtower's press is refused
unless `--why` quotes what the person said to it in that turn, any other session's is refused, and so is one over a remote
connection. The card's other choices and its dismissal go as before.

**Held prompts** (pilot #2243). The node holds the PermissionRequest hook of a session it started and answers it with
what the person decides, so nobody opens the session:

```bash
# <row id> is the session's row; <ask id> names the held ask
answer-ask session/<row id> <ask id> allow | deny [words] | answer <json of question to answer> | words <own words>
```

`allow` runs the call, `deny` gives the model the words as the tool's result, and `answer` allows an `AskUserQuestion`
with its input's own fields and an `answers` object. There is no `always`: always-allow rules are the watchtower's. It is
the person's command (or their grant's from another node), never a session's. `words` reads the person's own words
against the questions (one question takes them whole; several take a `question => answer` line each, or tags such as
`1A 2B`).

**The card** (`session-ask`, one per ask, subject `session/<row id>/ask/<ask id>`). Its detail names the session, its
flight and leg, and holds the whole call uncut, or every question. A permission prompt's card stands in For you at once,
silently, and says until when an answer surely counts (Claude Code's safety check ends its own prompt after 2 minutes);
it moves to the ring, and to the phone, only once the prompt is 2 min 30 s old. A question rings at once. Its buttons
are **Allow once** and **Deny it**; for one single-choice question a button per option and **Answer in your words**; for
several questions or answers the lists a reviewer's design card has. **Dismiss** denies the ask with the words that
nobody answers it. Answering and dismissing are the person's: the watchtower presses them only with the person's words in
`--why`. While an ask has its card, no `worker-waiting`, `session-waiting` or stall card stands beside it, no
investigator is started for it, and the time an investigator itself waits at one does not count toward its 45 minutes.
A card closes when its ask is answered or its session went on; one the node merely stopped holding stays.

**An answer that comes late.** Open asks, and those that ended without an answer, are kept in `session-asks.json` in the
data folder (owner-only, and the input, which can hold a secret, goes to no log), so a restarted node knows the exact call.

- **Claude Code ended the prompt itself** (its safety check, 2 minutes) or the session otherwise went on: the card closes
  as `ended by itself at HH:MM, the session went on`. For 30 minutes an answer to that card is still taken (`pilot
  answer`, or the watchtower with the person's words) and goes to the session as a say that says it came late.
- **The hold is gone but the prompt still stands** (the node restarted, the 12 hour bound passed, the request was closed,
  or a session started before the update cancelled its hook at 2 s): the card stays, and at the next look that finds the
  session still `waiting` it says that the request ended without a decision. It rings by the same patience as a held one:
  a permission prompt once it is 2 min 30 s old, a question at once. If a look finds that the session went on or is gone,
  or the same session asks something else 10 s or more after it, the card closes as above.
- **Why a plain say is not enough:** `pilot say` to a background session at a prompt reports `relayed` and the session
  stays blocked (measured on 2.1.358). Ending its process and resuming it with the words frees it: the call reads as
  `[Tool call interrupted: ...]` and the words are its next turn. So an answer to such an ask stops the session's process
  and resumes it, by the same path as for an idle one, so its name, model, options and jobs stay (never end-session,
  which cancels its jobs). Only such an answer does that; any other say to a waiting session goes as before. Dismissing
  such a card denies the same way.
- **A late Allow once** also lets the very same call through once: the next PermissionRequest of that session (under
  its new id after a resume) with the same tool and byte-equal input is allowed without asking, for 30 minutes. It is
  kept in memory only, so a node restart in between asks again.
- **An answer that does not arrive** (the say is refused or fails) leaves the card open with the reason on it, to press
  again; no allowance is kept.

- **Held:** a PermissionRequest the node does not allow itself, from a session on the node's roster (`SessionRoster`, or
  `PILOT_SESSION`), its subagents included, as the parent stands still meanwhile. Several asks of a session can be open at
  once. A person's own session and the watchtower (whose prompts come over its stream) get their 204 at once.
- **For how long:** a minute under the 12 hours that the entry's `timeout` allows, on the HTTP and the command form
  alike; `pilot-node hook` waits that long for this event only, and every other event keeps 2 s. An install made before
  has the 2 s timeout until setup or `hooks install` writes the new entry: Claude Code then closes the request after 2 s,
  which ends the ask, and the prompt stays in the session. The setup check says so and offers **Replace hooks**.
- **How it ends, once each:** answered; the request closed; a `Stop`, `StopFailure`, `UserPromptSubmit`, `SessionStart`
  or `SessionEnd` hook of the session (not a subagent's; a `PreToolUse` is no sign, as calls run side by side); two looks
  of the tracker in a row, each more than 10 s after the hook, that find the session unlisted, without a process or with a
  status other than `waiting`; the bound; the node stopping, which answers every held request with 204 as it begins to
  stop. Only an answer says anything to Claude Code: the rest are a 204, which leaves the prompt as it was.
- **After an answer** the hooks' state says working at once, as for a call the node allows itself, unless another ask of
  the session is still open.

Measured with Claude Code 2.1.358, `claude --bg --permission-mode auto`, HTTP hooks:

1. An answer after 20 s, 40 s and 390 s of holding is taken: allow runs the call, deny gives the model the message as the
   tool result.
2. That includes the prompt of the built-in safety check in auto mode: allow after 20 s ran the call, though the docs say
   that Claude Code can ignore it there.
3. The safety check's 2 minute clock runs on while the hook is held: the call was denied at 120.0 s, and Claude Code did
   **not** close the HTTP request, so an open connection does not mean that the prompt still stands.
4. `claude agents --json` says status `waiting` for as long as the prompt stands, held or not.
5. PermissionRequest alone answers `AskUserQuestion` too: `decision: {behavior: allow, updatedInput: {<the input's own
   fields>, answers: {<question text>: <label>}}}`, and the session reads as waiting meanwhile (under a PreToolUse hook
   it reads as busy).
6. The input has no `tool_use_id` and nothing that says which kind of prompt it is.

```bash
pilot-node hooks install [--settings <file>] [--node-socket <path>] [--data <folder>] [--hooks-port <port>]   # default: ~/.claude/settings.json
pilot-node hooks remove  [--settings <file>]
```

`install` adds one handler per event (SessionStart, UserPromptSubmit, PreToolUse, PermissionRequest, Notification,
Stop, StopFailure, SessionEnd), beside whatever hooks the file has, and a second install changes nothing; `remove`
takes out only pilot's, of both kinds below. Every event but SessionStart is an **HTTP hook** to the node's hooks port
(`http://127.0.0.1:47733/api/v1/hooks`, `--hooks-port`) with `Authorization: Bearer <token>`, timeout 2 s (PermissionRequest:
12 hours, see **Held prompts**), so a hook
starts no process: before this each tool call started one to two `pilot-node` processes, and a Bash call waited for
one. The token is the `hook-token` file in the data folder (made on first use, owner-only on Unix) and is written
literally in the header, not through settings' `env`, which would export it to every tool process. A running node makes
the token once and hands that one value to the port's check, to what setup writes and to a designer's guard, so a data
folder that cannot keep the file still gives them one token. A designer's guard settings carry the token too, so they go
to the owner-only `designer-settings.json` in the data folder and the designer gets `--settings <that path>`: the token
is never on a command line. That file, like the inline entry, also holds `remoteControlAtStartup` false, as
every other session the node starts gets it (see **The watchtower**). SessionStart takes
only a command in Claude Code, so it keeps exec-form async `pilot-node hook`, which forwards the hook's stdin to the node
and always exits 0, printing nothing but the node's answer (below). An older install made of `pilot-node hook`
commands is replaced in place, and setup reports it as one to replace (**Replace hooks**). Setup also says so when the
node could not bind its hooks port (another program holds it; the hooks then stay commands) and when the user's
`allowedHttpHookUrls` leaves the hooks URL out, since Claude Code would skip the hook.

**With the node down, an HTTP hook costs its refused connect.** On Windows a refused loopback connect takes about 2 s
(DE1, 2026-12-13: 2,024 to 2,065 ms over 5 connects to a closed 127.0.0.1 port), so each hook waits that long or until
its timeout; Linux refuses at once. A machine that runs without its node uses `pilot-node hooks remove`.

**The hooks port and the MCP port take a connection from a program of the node's own user alone** (`OwnUserOnly`). The node asks the
system whose it is as it accepts one: on Windows for the process at the other end and its user, on Linux for the user the socket belongs to.
What it does not find is closed, with a line in `node.log`. So a token is good for this user only, although it stays good across every restart
of the node, as a session outlives the node that wrote it. macOS is not asked, and there the token is all that is checked. The ports are fixed,
and while the node is down it holds neither: what a hook or a tool call says then goes to whatever program listens there, and the answer comes from
it. So where others have an account on the computer (`SharedComputer`: a profile on Windows, a login in `/etc/passwd` on Linux; a computer that
does not say counts as one) nothing is pointed at either port: the hooks are `pilot-node hook` commands and the sessions' MCP server is on stdio,
both by the node's socket, which is in a folder of this user's alone. What pointed there before is written again as the node starts
(`OffThePorts`): the sessions' MCP configs and the designer's guard in the data folder, and by the node on the default socket the hooks, the merge
guard and pilot's MCP server in the person's own settings, with a line for each in `node.log`. A session that runs already keeps what it read when
it began, so the node goes on holding both ports and answers it there until it ends.

**The Stop gate: nothing is left behind in a plane.** A session that ends its turn in a flight's plane (its cwd the
plane's worktree or a folder in it, of a flight not landed) with files not committed there is sent back: the node
answers `{"decision":"block","reason":"…"}`, the reason naming the files (`git status --porcelain`, the first three, read with `-uall` so a new folder lists its files) and telling it to commit real work, revert a scratch edit to a tracked file (`git restore --staged --worktree`), or delete an untracked scratch file, and Claude Code carries on with that as the session's next instruction. Once
per turn: a stop Claude Code marks `stop_hook_active` (one a Stop hook already sent back) is let through, and if the
files are still there the node rings (`stopped-uncommitted`, about the flying leg, with **Tell it to commit**, **Tell it to revert them** when every file is a tracked modification, and **Tell it to delete them** when every file is untracked); a later
stop with the plane clean closes the ring. Commits not yet pushed are not the flying leg's own worker or ticker's to be nudged or rung for at all (#1834): its leg's finish pushes them, and `LegWatch`'s idle ladder (`IdleGrace`, its nudges, `worker-idle`) catches a worker that stopped without finishing; an open `stopped-unpushed` ring is left as it is and a push closes it. A `stopped-unpushed` ring closes once its branch is on origin, whatever pushed it: at once on the node's own push (open-pr, leg finish, early push, review start), and at the next minute sweep for any other push (by hand or from another clone), the sweep also closing the ring of a landed flight or a gone plane (#2024). A session the node has no row for or a non-current session keeps the nudge then ring, once per newest unpushed commit (a later stop at the same commits is let through and the open card stays until a push closes it; new commits start a fresh nudge then ring). With no leg flying and every leg done, a session the node started for the flight (a worker, validator, ticker or planner of any leg) is never nudged or rung for, whatever `LegCommander.OpensPrItself` says, since the node's own open-PR step (pending, or held by the start gate) or its review start pushes; any other session is let through while the node opens the PR itself, and keeps the `flight_pr` nudge then ring only while it will not (the PR is open, the flight is on the owner's hold, the node is in maintenance or does not advance flights, or someone took out the last planned leg) (pilot #2024). The ring's choice is 'Tell it once more' and never tells a worker to push. The idle ladder also waits out a running background task of the worker (the same transcript reading, the same bound) as it does a job of its own: no nudge, no ring, one Handled line. A held stop is logged and recorded with its reason, `files not committed` or `commits not pushed` (a failed job's `EndedBecause` reads `stop held: <reason>`). Three exceptions let the flying leg's own worker or ticker stop in a dirty plane with no nudge, no ring, and an open ring left as it is: a job of the leg queued or running (#1533), one that ended during the session's current turn (since its previous stop) whose end is relayed to the session or still to be told (#1705), or a Claude Code background task of the session's own (a `run_in_background` Bash or PowerShell, a Monitor) that its transcript shows started and not ended (#1834): the node reads the transcript by offset (`BackgroundTasks`), a task's `<task-notification>` with a status or a successful `TaskStop` ends it, and it counts as live work for 15 minutes from its start (a Monitor's own timeout when shorter), so a task a crash left without a notification holds nothing for long. Only a plane the node flies counts, not Claude Code's own worktrees beside
it under `.claude/worktrees`; every other session, a subagent and any other event get no answer. This is why Stop's
handler is not `async`: Claude Code never reads an async hook's output. It waits for the node at most 2 s (a
PermissionRequest longer, see **Held prompts**), and no
node, a slow one or a hook it cannot read prints nothing, which lets the stop through.

**The merge guard: merges lead back to the node.** `pilot-node merge-guard` is a second hook, installed user-wide by
`pilot-node setup` (the **Merge guard** check; `pilot-node hooks remove` takes it out with the others) as a `PreToolUse`
HTTP hook on the tools that run a shell line (`Bash`, `PowerShell`, the sessions' main shell on Windows, and `Monitor`), and on `Grep`, `Glob` and `Read` for the search rule, to
`POST /api/v1/hooks/guard` on the hooks port, with the same token and `X-Pilot-Session: $PILOT_SESSION` (`allowedEnvVars`), timeout 5 s:
above what the guard gives git in all (2 s a call, and no further one once they took 2 s), as a deny that arrives after the timeout is
lost and the call runs. The `pilot-node merge-guard` command stays for a node that serves no hooks port. It binds the sessions the node
starts, by their folder (a plane, the watchtower's) and, in any other folder, by `PILOT_SESSION` or the roster (see the test guard below);
a person's own session merges as they say. It reads the hook's JSON and refuses, naming `pilot flight merge <code> <head>` (or the Merge
button on the flight's card), a command with a part that merges, or writes to `main`, `master` or the repo's default branch (`origin/HEAD`):

- **`git push`** to one of them: a refspec's right side by any name git takes (`HEAD:master`, `+main`, `:main`, `heads/main`, a pattern
  such as `refs/heads/*`), `HEAD` and `@` read as the checkout's branch, `:`, `--all`, `--branches` and `--mirror`, and a push that names no
  branch from a checkout on the default one, or where git's configuration sends it there (`push.default`, a remote's `push` and `mirror`, a
  branch's upstream, `-c` on the line included). `git send-pack`, `git subtree push` and `git submodule foreach` are read too, and an alias is
  read as what it stands for. The refusal adds that a change another repo needs is recorded with `pilot follow-up <owner/name> --package`,
  whose flight the node pushes and opens the PR for (PIL401).
- **gh:** `gh pr merge`; `gh api` with any method but GET on `pulls/N/merge`, or on `merges`, `merge-upstream`, `contents` (which writes the
  default branch unless `branch` names another), `git/refs` or a branch's `rename` where it reaches a default branch; the GraphQL mutations
  that merge or write a branch (`mergePullRequest`, `enqueuePullRequest`, `enablePullRequestAutoMerge`, `mergeBranch`, `createCommitOnBranch`,
  `updateRef`, `updateRefs`, `createRef`, `deleteRef`); what makes another branch the default one; one of gh's own aliases for any of these,
  where it is used and where it is made; and `enqueue` and `ready` of the merge-queue skill's script. A request to GitHub's API by `curl` or
  `Invoke-RestMethod` is read as gh's is. What a call sends is read where the line has it (a field, a file, a heredoc, a variable the line
  sets), and a GraphQL query that cannot be read before it runs is refused, saying so.
- **Releases of the repository that nodes update from** (`NodeUpdater.Repo`): `gh release create|upload|edit|delete|delete-asset` and the
  same over `gh api`. Its workflow makes those; another repository's releases pass.

**A job is read as the shell is.** What a session of the node's hands it to run (`pilot run`, a `--restart-if`, a run for another node,
`pilot bench`, a leg's check) the node reads in the same way before it is reviewed or queued, and refuses in the same words
(`MergeGuard.DecideJob`). The merge rule does not read the person's own runs, nor their own sessions'; the search rule below does read their
sessions'. The guard covers the ways that come up, never all there are: it keeps a session to the node's way of merging, and what the account
may do at all is GitHub's to say.

A line is split on `&&`, `||`, `;`, `|`, `&`, newlines, backticks and parentheses outside quotes and each part is matched, after
leading `VAR=x`, shell keywords (`if`, `then`, `do`, `!`, `{`…) and wrappers (`sudo`/`env`/`command`/`nice`, `timeout <duration>`,
`xargs`), and with `gh`'s `-R`/`--repo` value skipped before `pr` or `api`; a bash backslash-newline joins the line, a
heredoc's body (`<<EOF` … `EOF`) and a PowerShell here-string (`@'`…`'@`) are text, not commands; a `$(…)` or backticks inside double quotes are commands of their own
(so `git commit -m "$(cat <<'EOF' … EOF)"` is a commit whatever quotes its body holds, and a merge inside one is still refused); a redirection (`2>&1`, `> /dev/null`) is not a refspec, and
`git push --tags` alone moves no branch and passes (`--follow-tags` pushes the branch too); `cd` and `git -C` move where the checkout is read, with `~`, `$HOME` and Git Bash's `/c/…` mapped to
real paths (a `cd`, `pushd` or `Set-Location` inside `( … )`, `$( … )` or backticks is gone when they end, and `popd` / `Pop-Location` undoes a
`pushd` / `Push-Location`, so the push after `(cd ../main && git fetch)` is read where the session is), and `bash -c '…'` (also in combined flags, `-lc`, `-ec`), `eval`,
`cmd /c` and what a shell gets on its stdin (`bash <<'EOF'`, `echo … | sh`) are read inside. A variable that the line itself sets is read as its value (`B=main; git push origin HEAD:$B`).
A `#` that starts a word outside quotes is a comment to the end of the line (in PowerShell `<# … #>` too), so a merge or an apostrophe in
one is no code. A `PowerShell` call is read with PowerShell's own quoting (the backtick is the escape, a
backslash is a path's, `''` and `""` are literal quotes), split on `{` and `}` too, and `Set-Location`, `iex` /
`Invoke-Expression` and `pwsh -Command '…'` (`-EncodedCommand` too) are followed as `cd`, `eval` and `bash -c` are, and a leading `$name =` assignment is skipped
(`$out = gh pr merge 1` is a merge). It also refuses a background session started without the machine's prefix: a `claude`
call with `--bg` and a name (`-n NAME`, `--name NAME`, `--name=NAME`), through wrappers and `pwsh -Command` too, whose name does not start
with `<machine>-` (case-insensitive) is denied, the reason giving the prefixed name to use (`de1-tia1241-nudge`). The machine is
resolved as the node does, without asking it: the `machine` it saved in `settings.json` of the default data folder, else
`PILOT_MACHINE`, else the machine name's; a `claude` call without `--bg` or a name passes. Every brief (worker, validator, planner,
reviewer, PR reviewer, watchtower) tells the session the same rule, with the node's machine code written out. Everything else, a push of a
flight branch included, passes untouched.

**The search guard** is a third rule of the same handler (#2256; `MergeGuard.Search.cs`, `MergeGuard.SearchTools.cs`, `SearchPlaces`). Unlike
the other two it binds **every session on the machine, the person's own too**, and never a line the person types themselves. It refuses:

- a recursive search (`find`, `Get-ChildItem -Recurse`, `ls -R`, `dir /s`, `grep -r`, `rg`, `fd`, `findstr /s`) that starts at a drive's root,
  at the folder of all home folders, at a home folder or a OneDrive folder, or at any folder that holds one of these;
- anywhere under OneDrive, a search of contents (`grep`, `rg`, `Select-String`, `findstr`, and a listing handed by `-exec`, `xargs` or a
  PowerShell pipe to one of these or to `cat`, `head`, `tail`, `wc`, `strings`, `file`, `md5sum`, `sha1sum`, `sha256sum`, `7z`, `unzip`,
  `zipinfo`, `tar`, `exiftool`, `Get-Content` or `Get-FileHash`; any other program, and a `ForEach-Object` block, is not seen) and a
  recursive listing that names no file extension, since reading any part of a file that is online only downloads it;
- with Claude Code's own tools: a `Grep` or `Glob` that searches as widely (a `Grep` anywhere under OneDrive, a `Glob` there that names no
  extension), and a `Read` of a file with the attribute `0x400000` (recall on data access, which only Windows sets; a network path is not asked).

A search of a closer subfolder passes, as does any line the reader cannot make out (fail-open). The refusal names the better command. The shell
line is read by the merge guard's own reader, so wrappers, `bash -c`, `cd`, variables set in the line (one that holds only a place, such as
`$HOME`, `~` or `/`, included) and the words of a `for` or `foreach` count, and `find` is read as Git Bash's or as Windows' own by its switches.
After a `cd` to a folder the line does not say (`cd -`, `cd "$(mktemp -d)"`) a relative path is not read. A folder is OneDrive's when it is one
the client's variables name or lies in one, or is called `OneDrive`, `OneDrive - ...` or `OneDrive-...` (the last as written here, so a clone
named `onedrive-sync` is not). A node whose installed hook has the older matcher (no `Grep`, `Glob` or `Read`) is told so on the **Merge
guard** check, and the guard must be installed again (`pilot settings setup merge-guard`).

A job is read too (`pilot run` and its `--restart-if`, a bench's lines, a leg's check), before anything is reviewed or queued, whoever's session
hands it over, from this machine or another. A run for another node (`--node`) is read by that node, which alone knows its home and OneDrive
folders, and its refusal comes back to the sender. What a line reader cannot see (`os.walk`, `Path.rglob`, a recursive glob in a script) is the
script review's to refuse; a run verdict it kept from before this rule is asked again once.

Time per shell line, the guard's median of 5000 calls on DE1 (Release), without the search rule and with it: in a plane, `git status` 45 and
46 µs, `rg x src` 46 and 75 µs, a 40-line heredoc commit 67 and 68 µs; in a person's own session, `git status` 4 and 9 µs, `rg x src` 3 and
11 µs, the heredoc commit 23 and 59 µs. A `Read` through `pilot-node merge-guard` took 222 ms (median of 30, process start included; the HTTP
hook was not timed).

**The test guard** is a second rule of the same handler (one entry installed and checked, not two; `TestGuard`). In a session the node
started (worker, validator, planner, reviewer, fixer, watchtower) it refuses a direct `dotnet test` and a `dotnet build` of a `.sln`,
`.slnx` or `*Tests*.csproj`, pointing at `pilot test`, `pilot build` or `pilot run -- <command>`, or the leg's check; `dotnet --version`, `--list-sdks`, `--info`, `restore`,
a `dotnet build` of anything else and anything under `pilot run --` pass, and a person's own session is untouched. The command line is
split as the merge rule splits it (wrappers, `cd x &&`, `bash -c`, `pwsh -Command`, PowerShell quoting). The hook is its own
process and cannot ask the node who a session is, so the node marks its sessions two ways and either is enough: `PILOT_SESSION=<role>` on
the `claude` call that starts or resumes it (`ClaudeCli.StartInfo`), and its job id in `node-sessions.json` in the data folder
(`SessionRoster`), because `claude --bg` hands the session to a daemon whose hooks may not see that call's environment. The roster is
read from the default data folder, as the merge rule reads the machine's prefix. Like `pilot-node hook` it
is fail-open (input it cannot read passes, exit 0 always) and never calls the node; the node's own merge
(`pilot flight merge` runs `gh pr merge` itself) is not a session's tool call, so the hook never sees it.

**The stray sweep** (`StraySweep`, pilot #909) is what catches what the guard did not stop: a process of the node's own tree that
outlived what started it (a job's `testhost`, a shell that never ended; one such fixture spun a core for four days). Every 5 minutes
(a `PeriodicTimer` on the node's `TimeProvider`, first look a minute after start) it reads the OS process table through
`IProcessTable` and hands `StrayFinder` the jobs (their wrapper's pid and start, time limit, and the descendants `JobTree` saw below
them, which it keeps after the job ends while any lives) and the sessions (the tracker's live pids; ended rows by their plane and end
time, a live session before an ended one in the same plane). The finder names a stray when its owner ended more than 2 minutes ago,
when a running job is over its time limit by more than a minute, or when it is busy (0.5 cores or more over 30 s or longer) under a
session that has been idle for 10 minutes; a process under a session the node did not launch (a person's own) is never one. Each stray
gets one For you card (`stray-process`, subject `process:<pid>@<start>`) naming the process (pid, name, command line, start, age, CPU
time), its owner, why, and the exact kill command for the OS (`Stop-Process -Id <pid> -Force`, `kill -9 <pid>`). A dismissal holds for a day for the same
pid and start (not for a later process that reuses the pid), and the card closes by itself once the process is gone, or, with its own outcome, once the sweep no longer finds it a stray. The node ends a stray
itself, through `IProcessTable.Kill`, only in the cases below, and only when the start still matches; it tries once, says so on a
Handled `stray-killed` card and in node.log, and a process that survives is named on a card at the next sweep. One case is a toolchain
helper (#2142, `ToolchainHelpers`, a short list of exact names: `vctip.exe`, the C# compiler server, an MSBuild `/nodemode` node) left by
an owner the node started that has ended, where the process is tied neither by folder nor by session id. It gets no card, and neither does
its own `conhost.exe`, not even when the helper survives its end and is named. The compiler server and an MSBuild node are shared, so while
the node sees a build alive anywhere on the machine (#2164, also a live `csc` or `vbc`; which builds it sees is said below) they are held: left running with no card and no row, looked at again at the next sweep, and still seen by the busy
look below. Every other leftover of an ended job, a `testhost` included, is only named. A node session's own `claude` is also found by identity, wherever it hangs (#1354): a process whose command line starts
one of the session's ids (`--session-id`, else `--resume`) under its name (`-n`), started by the row's end plus the 2 minute grace, belongs to
that session, so a session whose row reads ended while its process runs on below Claude Code's own launcher is still seen
(se1-fix-tianwen-2480 span a core for 33 h that way). The node ends such a process itself only while it spins (0.5 cores or more since
the last sweep): once its row has ended, or while its live session is idle; a quiet one is only named, as the row may have ended while
the session still works (#1355). The watchtower's own process is never ended for spinning while its row is live, only named. The node's own press on a stray card
(`NodePress`) never ends a process found by session id either: a quiet one is the person's to end. Anything else is only named. A landed flight is the exception (#1270): when it lands, the node ends the strays of its sessions at once, with no 2 minute grace, those descended from a session and those only working in its plane folder, before the plane is removed, and again on every later sweep; the landing's Handled line names what it ended. The hold of a shared helper stands here too: while a build is seen, a landed flight's compiler server or MSBuild node is left running, even one working in its plane, and a later sweep ends it. Separately, the sweep looks at every process on the machine, the node's or not:
one that used 0.8 of a core or more in every interval between sweeps for 30 minutes, and is no running job's (a job's time limit bounds
those), rings a `busy-process` card with its pid, command line, owner (a node session, found by pid or by its session id and name, or none)
and kill command, and an End press for the person (`end-stray`); with the investigator on, its action or issue outcome on the card holds that process's card for a day as a person's dismissal does (PIL1709); that settling or a person's dismissal also holds, for the same day, the next busy process of the same chain (PIL1884): the same image name, and a shared ancestor that names the work (a script runner such as `pwsh -File chain.ps1`) still running with the same start, found by walking up from the process and stopping at a terminal, an interactive shell, a Claude session or the node (`ProcessChain`; the card stores it as `CardRow.Process`, optional, so `NodeWire.Version` stays). No card or investigator run starts for it, it stays in `pilot strays` and can be ended there, and the hold survives a restart; the node never presses it, and offers no End for itself or the shell's,
browser's or Windows' own processes. A break in the computing starts the half hour again, and the card closes once the process stops
computing or is gone. One process is left out while it has work: the shared C# compiler server (VBCSCompiler, or dotnet running
VBCSCompiler.dll) computes for whichever build connects, so its half hour restarts at every sweep that finds a building dotnet or MSBuild
alive, in a job's tree or outside any job (#2164). A dotnet run or dotnet test with a child other than a build tool is past its build, and
an idle MSBuild `/nodemode` worker is none. An open card of the server then closes saying a build is running that it may be compiling for,
and its next card is no repeat. Known limits, for this and for the hold of a shared helper: builds are seen at each 5 minute sweep, not between two; a build Visual Studio
runs (in `devenv` and MSBuild `/nodemode` workers) is not seen; and a solution-wide `dotnet test` stops counting once a test host is its
direct child, though other projects may still compile. A shared helper can so be ended under such a build. The node's own jobs are no
clients of one (`BuildEnvironment` turns node reuse and shared compilation off). The strays also ride on the machine row (`MachineRow.Strays`, optional, so `NodeWire.Version`
stays), which `pilot strays` lists with each one's why, command line and kill command, and the Machine part of `pilot status` shows
as a `strays` line with one line under it for each (with `--node`, both name the node and their commands carry `--node`). The sweep remembers a session's last process (pid and start, the first start seen for
that pid) in memory only, so that a leftover of a session that ended can be tied to it by the lost parent's pid; a pid whose start
changes while the session lives is forgotten, and a session that ends across a node restart is tied only by its folder or command line,
so it is named on a card and never ended: a safe limitation.

A session the API stopped (its transcript's `apiError`, `usage_limit_reached` with when the limit resets) shows as
**stopped** with why and when it can go on, hooks or not.

## The wire (`NodeWire.Version` 3)

| Route | What it does |
| --- | --- |
| `GET /api/v1/node` | Which node this is: wire version, build version, machine, pid, started at, data folder, socket, stream. On the LAN without a grant only its names, the wire version and how the two are paired, and `unpaired`. |
| `GET /api/v1/events` | A grant's on the LAN. The event stream, a WebSocket: a snapshot carrying the current number, then deltas each numbered one past the last. `?since=<n>&stream=<id>` resumes with the deltas after `n`, or a snapshot when the node no longer holds them or has another stream. |
| `POST /api/v1/commands` | Every command, `{verb, target, args, who}`. The result is the response and a `commandResult` event on the stream. Verbs: `note node <text>`, `say session/<id> <text>`, `compact session/<id> [focus]`, and the flight and review verbs above. |
| (cards) | `answer card/<id> <choice>`, `dismiss card/<id> [why]`: verbs on `POST /api/v1/commands`. |
| `GET /api/v1/sessions/<id>/transcript?after=<n>` | A session's transcript as entries after the n-th (its last 300 without one); a grant's on the LAN. |
| `GET /api/v1/chat?after=<n>` | The watchtower's conversation as one feed across every watchtower there has been: a `ChatPage` of entries after the n-th (the last 300 without one) with a `divider` entry where a fresh watchtower began, whether it is working, its pending question and choices, and what is queued for it (see The chat); a grant's on the LAN. |
| `GET /api/v1/jobs/<id>` | One job's row, live or kept on the node's disk after it left the live state; 404 when there is none; a grant's on the LAN. |
| `GET /api/v1/spend?window=` | What the token ledger says was spent over `5h`, `today` or `week`; `/spend/waste`, `/spend/flight?code=` and `/spend/tokens` read the same ledger; a grant's on the LAN. |
| `GET /api/v1/logs?which=gui\|node&tail=` | The end of the node's `logs/gui.log` and `logs/node.log` (both without `which`, 50 lines without `tail`), with the machine's name; a grant's on the LAN. |
| `GET /api/v1/decisions?flight=&kind=&since=` | The black box's decisions, oldest first; a grant's on the LAN. |
| `GET /api/v1/settings`, `/api/v1/settings/checks` | The node's settings and setup checks (see Settings); a grant's on the LAN, read only. |
| `GET /api/v1/jobs/<id>/log` | The end of a job's output: its last 200 lines from its last 64 KiB, the log's length, and whether it was clipped; a grant's on the LAN. |
| `GET /api/v1/repos` | The repos a flight can be made in, with their GitHub names; a grant's on the LAN. |
| `GET /api/v1/repos/status` | Each repo's state, a `RepoStatus[]` from the node's cache (see Repo status); `?refresh=true` waits for a fresh read. A grant's on the LAN. |
| `GET /api/v1/repos/issues?path=` | A repo's open issues, through gh; a grant's on the LAN. |
| `POST /api/v1/grants` | Another machine's ask to be paired with this node, `{name, bothWays, wire}`; its ticket, with the first message of the pairing. 409 when its pilot is older than wire 50, whatever it asks for. `GET` alone lists the grants given, to this machine only. |
| `GET /api/v1/grants/<id>` | Where an ask stands: pending, accepted, declined, withdrawn or unknown. |
| `POST /api/v1/grants/<id>/key` | The asker's key for a pairing; the node's comes back, and its card rings, on which the asker's code is typed. |
| `POST /api/v1/pair-back` | The end of a pairing, over the encrypted connection: the asker says that this node's code was typed right there, and is let in. |
| `GET /api/v1/caller` | Whether the node sees an assistant in the program that asks (Who is speaking), for a command of that program to another machine's node. This machine only. |
| `POST /api/v1/hooks` | One Claude Code hook's stdin, as `pilot-node hook` forwards it, or as Claude Code's HTTP hook posts it to the loopback hooks port 47733 (from a program of the node's own user, with the bearer token from `hook-token`, 401 without); 204, or the answer to a Stop it holds or a permission it allows. |
| `POST /api/v1/hooks/guard` | The PreToolUse of a shell call (Bash, PowerShell, Monitor) or of a Grep, Glob or Read, on the hooks port like the route above: the merge guard's, the search rule's or the test guard's deny, or 204. |

HTTP responses come in a `ResponseEnvelope` (`response`, `error`, `statusCode`, `success`); stream events are sent
bare, each with its `kind` and `seq`. A client that falls behind is closed and resumes with `since`.
