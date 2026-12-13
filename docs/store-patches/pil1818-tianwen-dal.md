# PIL1818: TianWen.DAL moves from TIAN to DAL (a one-time patch of DE1's archive)

## Why

Pilot #1818 found that TianWen.DAL's flights were coded TIAN (tianwen holds TIA, and the old `FlightCodes.PrefixFor`
lengthened the name instead of trying its later segment). The owner, on #1818 (2026-12-13): "file that with the pilot,
maybe this one time we patch this in the data". So there is no per-repo prefix setting and no `--prefix` option. The
rule is fixed for new repos (a dotted name tries its later segments first, so TianWen.DAL with TIA taken is DAL), and
TianWen.DAL itself moves by re-coding the records that pin TIAN today: its two flights, TIAN1 (PR TianWen.DAL#14) and
TIAN15 (PR TianWen.DAL#16). Both have landed, so no live plane, branch or PR is renamed under a running flight.

`PrefixFor` takes the prefix of the repo's newest flight, live or archived. With TIAN1 and TIAN15 re-coded DAL1 and
DAL15, TianWen.DAL's next flight is DAL<issue>.

## What is patched

Only the node's archive folder, `%LOCALAPPDATA%\pilot2\archive\flights\`, and in it only two files:
`TIAN1.json` becomes `DAL1.json` and `TIAN15.json` becomes `DAL15.json`, by
[`recode_archived_flight.py`](recode_archived_flight.py). Each file is one `ArchivedFlight`, camelCase as
`PilotJsonContext` writes it. The script re-codes these identifier fields, and nothing else:

| Field | Before | After | Who reads it |
|---|---|---|---|
| `row.code` | `TIAN1` | `DAL1` | `FlightArchive`'s index (keyed by it, whatever the file is called), `PrefixFor`, `Next` |
| `flight.code` | `TIAN1` | `DAL1` | `pilot status DAL1`, a restore |
| `legs[].flight` | `TIAN1` | `DAL1` | the legs shown with the flight, a restore |
| `cards[].id` of shape `<code>c<n>` | `TIAN1c3` | `DAL1c3` | `FlightArchive.Note` counts it for `HighestFlightCard`; a restore |
| `cards[].subject` | `flight/TIAN1`, `flight/TIAN1/<leg>` | `flight/DAL1`, `flight/DAL1/<leg>` | `Archiving.IsHandledAbout` (`FlightMove.IsAbout`) |
| `cards[].choices[].target` | `flight/TIAN1...` | `flight/DAL1...` | a card's button after a restore |
| `cards[].aboutCard` of shape `<code>c<n>` | `TIAN1c1` | `DAL1c1` | the card it closes with |

A node-wide card id (`c812`) is not a flight code and stays; its subject is re-coded like any other. The matching is
exact (`TIAN1c3` is re-coded with TIAN1, `TIAN15c3` is not), and the file's name follows `row.code`, as
`FlightArchive.Read` and `Save` need (they open `<code>.json`).

Each run keeps the original, byte for byte, as `<from>.json.pre-pil1818`. That name is not `*.json`, so the node
does not load it. The new file is written as `<to>.json.tmp` beside, moved into place, and only then is the old file
removed. The script refuses, writing nothing, when `<from>.json` is missing, when the backup already exists, when
`<to>.json` exists or any archive file already holds `<to>` as a code, a leg's flight or a card id, or when the row's
`repo` is not the repo named.

## What is left as history, and why

Every record below still names TIAN1 or TIAN15 after the patch. None of them is read to choose a prefix or to find an
archived flight, so none can bring TIAN back, and rewriting them would falsify what happened. The list is the whole set
found on DE1 on 2026-12-13 by a read-only survey: every string in `store/snapshot.json` walked for TIAN1 or TIAN15 as a
whole code (not TIAN150, not TIAN1c3 counted as TIAN15), and every other file under `%LOCALAPPDATA%\pilot2` searched for
either code in its name or text (the job logs, clones, captures, attachments and designs by name only). What nothing
reads to choose a prefix or find an archived flight: `FlightCodes.PrefixFor` reads only the live flight rows and the
archive's rows, `FlightArchive` only its own folder, `LandedBranchSweep` the flight's branch, and `MaintenanceJobs.Plan`
the archived flight's `worktree`; none of them reads a job's or a session's `flight`.

- **The branch and worktree fields of the two files** (`flight.branch` `flight/tian1`, `flight.worktree`
  `...\.claude\worktrees\tian1`). The branch is a real git branch (`LandedBranchSweep` deletes it by this name once
  `branchDeletedAt` is null; TIAN15's was deleted 2026-12-13), and the worktree path is how `MaintenanceJobs` finds the
  flight's transcript folders. The script prints them as kept.
- **Free text in the two files**: titles, leg goals and reports, card titles, details and outcomes. The script prints
  every kept field still naming the old code.
- **The PR titles of TianWen.DAL#14 and #16 on GitHub**, and their commit messages on TianWen.DAL's main ("TIAN1: ...").
  Landed history; the PR number links the archive row to them.
- **The journal and its `.bak` files** (`store/journal.jsonl`, `journal.jsonl.bak-*`). They hold `flightAdded`,
  `legAdded`, `cardAdded`, the job and session events and, once step 1 has run, the `flightArchived` event for TIAN1
  and TIAN15. Replay never opens the archive: `flightArchived TIAN1` only removes TIAN1's row, legs and Handled cards
  from the replayed state (`NodeState.RemoveArchived`), and it is fine that the archive has no `TIAN1.json` any more
  (see the next section). A compaction folds the events away in its own time.
- **The snapshot and its `.bak` files** (`store/snapshot.json`, `snapshot.json.bak-*`). The snapshot is the live state
  a compaction wrote, not events: its `flights`, `legs`, `cards`, `jobs` and `sessions` collections. On 2026-12-13 it
  held the two flight rows and four leg rows of TIAN1 and TIAN15 (they leave it when step 1 archives them, into the
  files this patch re-codes) and 20 of their cards (`TIAN1c<n>`, `TIAN15c<n>`, all closed, which archiving moves into
  the same files). What stays in it after the patch:
  - **17 job rows** (9 with `flight` TIAN1, 8 with TIAN15; their `cwd` ends in `worktrees\tian1` or `tian15` and 13
    have an `ownerName` like `de1-tian1-plan`). Archiving takes only the flight row, its legs and its Handled cards
    (`NodeState.RemoveArchived`), so a job row keeps the code it ran under. It is the record of what ran, read by
    `pilot jobs` and the job pages, and by nothing that chooses a prefix or finds an archived flight.
  - **11 session rows** (3 with `flight` TIAN1, 8 with TIAN15; names like `de1-tian1-plan` and `de1-tian15-review`,
    3 with a `cwd` under the worktree). The same reason: the session ledger's record of who flew the flight, under the
    name it was started with.
  - **2 cards about other flights** whose cause, detail or summary mentions TIAN1 or TIAN15 in text, and any card about
    TIAN1 or TIAN15 that is not Handled when step 1 runs (none on 2026-12-13): archiving takes only Handled cards, so
    such a card stays live with its `flight/TIAN1` subject, as it was before the patch.
- **blackbox, the session ledger, spend, decisions and the reboot notes**: they record which session flew TIAN1, what
  it cost and what was decided, under the code it had then. Nothing reads them to find an archived flight.
- **`reviews/flights/TIAN1-0-passed.json` and `reviews/flights/TIAN15-0-passed.json`**: written by `PrMarks.PostAsync`
  as the body of the review it posts to the PR (`<code>-<round>-<verdict>.json`), then never read again.
- **`pr-heads.json`**: keyed by head branch (`flight/tian1`, `flight/tian15`), which is the real branch name, for the
  status line (`PrHeadsFile`); it drops a merged PR after 7 days by itself.
- **`start-options.json`**: the options each session was started with, by session name (`de1-tian1-plan` and the
  like; `StartOptionsBook`), so a resume starts it the same way. A session's name is never re-coded.
- **`logs/node.log`**: the node's log, history by nature.
- **The briefs** under `briefs/` that quote the codes (this flight's own, #1818's): text written for a session.
- **Other flights' text** that mentions TIAN1 or TIAN15 (a report, a review such as `reviews/flights/PIL1818-*.json`,
  a card about another flight).

## What a restart does after the patch

Read from the code, then proven on copies (below):

- **The archive index** (`FlightArchive`'s constructor) enumerates `archive\flights\*.json`, deserializes each and keys
  it by `row.code`. It ignores the file name, so `DAL1.json` is indexed as DAL1; a `.pre-pil1818` backup is not
  enumerated. A file whose name and `row.code` differed would be indexed under its row's code but fail `Read`, which
  opens `<code>.json`; the script keeps them equal.
- **A `flightArchived` event for a code whose archive file is gone** (the journal keeps `flightArchived TIAN1` until a
  compaction) only removes that code from the replayed state. Nothing in replay or start checks that the archive holds
  the code, and nothing writes it back to the archive. TIAN1 is not in the live state after replay (its own events add
  it and the archived event removes it), and not in the archive, so it does not come back, under either code.
- **The card counters**: `HighestFlightCard(DAL1)` gives what `HighestFlightCard(TIAN1)` gave (both read the same
  numbers off the re-coded ids), and `HighestNodeWideCard` is unchanged (node-wide ids are untouched).

## The controller's steps on DE1

Run these before the PR of #1818 merges. A plane must not write the live store or restart the node.

0. Go on only when `pilot status` shows no live TianWen.DAL flight other than TIAN1 and TIAN15. `PrefixFor` takes a
   live flight's prefix before any archived one, whatever the dates, so a TianWen.DAL flight made as TIAN<n> before the
   patch would keep the prefix TIAN after it. Land and archive such a flight first, then re-code it with the script as
   step 2 does TIAN1 and TIAN15.

1. Archive both flights, unless the sweep already has (it archives a landed flight after 7 days):

   ```
   pilot status --archived
   pilot flight archive TIAN1
   pilot flight archive TIAN15
   ```

   Go on only when `pilot status --archived` lists TIAN1 and TIAN15 for TianWen.DAL and
   `%LOCALAPPDATA%\pilot2\archive\flights\` holds `TIAN1.json` and `TIAN15.json`.

2. Run the script twice, from this repo's checkout:

   ```
   python docs\store-patches\recode_archived_flight.py %LOCALAPPDATA%\pilot2\archive\flights TIAN1 DAL1 TianWen.DAL
   python docs\store-patches\recode_archived_flight.py %LOCALAPPDATA%\pilot2\archive\flights TIAN15 DAL15 TianWen.DAL
   ```

   Each prints the fields it changed and the kept fields still naming the old code (titles, branch, worktree). Keep the
   output for the PR comment.

3. Restart the node so it reads the archive again: `pilot node restart`.

4. Check:
   - `pilot status --archived` lists DAL1 and DAL15 for TianWen.DAL, and no TIAN code;
   - `pilot status DAL15` shows its legs;
   - `node.log` since the restart has no `archive: ... is not read` line.

   Then comment the script's output and these checks on the PR.

5. Undo, if a check fails: put `TIAN1.json.pre-pil1818` and `TIAN15.json.pre-pil1818` back as `TIAN1.json` and
   `TIAN15.json`, remove `DAL1.json` and `DAL15.json`, and `pilot node restart`. Once the checks pass, the two
   `.pre-pil1818` files can stay as the record of what was there, or be deleted.

## How it was checked

On 2026-12-13 neither flight was archived yet (`pilot status --archived` listed no TIAN code), so the proof used two
files written by the node's own `FlightArchive.Save`, in the job's tmp folder, never under `%LOCALAPPDATA%\pilot2`:
TIAN1 and TIAN15 of TianWen.DAL, each with two legs, a flight card with a button (`TIAN1c1`, target `flight/TIAN1`), a
leg card pointing at it (`TIAN1c2`, subject `flight/TIAN1/second`, about `TIAN1c1`) and a node-wide card about the
flight (`c812`, `c907`). A scratch file-based app outside the plane (`#:project` on this plane's `src/Pilot.Node`), run
through `pilot run`, wrote them and then loaded the folder with the node's own `FlightArchive` and `FlightCodes`, before
and after the script.

Before, loaded by `FlightArchive`:

```
archive <tmp>/data\archive\flights: 2 rows
  TIAN15  repo TianWen.DAL  PR #16  landed 2026-12-12  branch flight/tian15  flight.code TIAN15
    leg TIAN15/first (Done)
    leg TIAN15/second (Done)
    card TIAN15c1  subject flight/TIAN15  about -  targets [flight/TIAN15]  IsHandledAbout=True
    card TIAN15c2  subject flight/TIAN15/second  about TIAN15c1  targets []  IsHandledAbout=True
    card c907  subject flight/TIAN15  about -  targets []  IsHandledAbout=True
    HighestFlightCard(TIAN15) = 2
  TIAN1  repo TianWen.DAL  PR #14  landed 2026-12-03  branch flight/tian1  flight.code TIAN1
    leg TIAN1/first (Done)
    leg TIAN1/second (Done)
    card TIAN1c1  subject flight/TIAN1  about -  targets [flight/TIAN1]  IsHandledAbout=True
    card TIAN1c2  subject flight/TIAN1/second  about TIAN1c1  targets []  IsHandledAbout=True
    card c812  subject flight/TIAN1  about -  targets []  IsHandledAbout=True
    HighestFlightCard(TIAN1) = 2
HighestNodeWideCard = 907
Find(TIAN1) = found
Find(TIAN15) = found
Find(DAL1) = none
Find(DAL15) = none
PrefixFor("TianWen.DAL", [TIA2645 of tianwen], rows) = TIAN
Next(prefix, 20, ...) = TIAN20
PrefixFor("tianwen", [TIA2645 of tianwen], rows) = TIA
```

The script, run on that folder, then again, then on a folder whose other file already held DAL1 and with the wrong
repo:

```
$ python recode_archived_flight.py <archive> TIAN1 DAL1 TianWen.DAL
TIAN1 -> DAL1 in <tmp>/data/archive/flights (TianWen.DAL)
backup: <tmp>/data/archive/flights\TIAN1.json.pre-pil1818
changed (11):
  Row.Code: TIAN1 -> DAL1
  Flight.Code: TIAN1 -> DAL1
  Legs[0].Flight (first): TIAN1 -> DAL1
  Legs[1].Flight (second): TIAN1 -> DAL1
  Cards[0].Id: TIAN1c1 -> DAL1c1
  Cards[0].Subject (DAL1c1): flight/TIAN1 -> flight/DAL1
  Cards[0].Choices[0].Target (DAL1c1): flight/TIAN1 -> flight/DAL1
  Cards[1].Id: TIAN1c2 -> DAL1c2
  Cards[1].Subject (DAL1c2): flight/TIAN1/second -> flight/DAL1/second
  Cards[1].AboutCard (DAL1c2): TIAN1c1 -> DAL1c1
  Cards[2].Subject (c812): flight/TIAN1 -> flight/DAL1
kept, still naming TIAN1 (11):
  row.title: TIAN1's work
  flight.title: TIAN1's work
  flight.branch: flight/tian1
  flight.worktree: C:\repos\sharpastro\TianWen.DAL\.claude\worktrees\tian1
  legs[0].goal: leg first of TIAN1
  legs[0].report: DONE TIAN1 leg first
  legs[1].goal: leg second of TIAN1
  legs[1].report: DONE TIAN1 leg second
  cards[0].title: TIAN1 landed
  cards[1].title: TIAN1's leg second finished
  cards[2].title: node-wide card about TIAN1
exit 0
$ python recode_archived_flight.py <archive> TIAN15 DAL15 TianWen.DAL
TIAN15 -> DAL15 in <tmp>/data/archive/flights (TianWen.DAL)
backup: <tmp>/data/archive/flights\TIAN15.json.pre-pil1818
changed (11):
  Row.Code: TIAN15 -> DAL15
  Flight.Code: TIAN15 -> DAL15
  Legs[0].Flight (first): TIAN15 -> DAL15
  Legs[1].Flight (second): TIAN15 -> DAL15
  Cards[0].Id: TIAN15c1 -> DAL15c1
  Cards[0].Subject (DAL15c1): flight/TIAN15 -> flight/DAL15
  Cards[0].Choices[0].Target (DAL15c1): flight/TIAN15 -> flight/DAL15
  Cards[1].Id: TIAN15c2 -> DAL15c2
  Cards[1].Subject (DAL15c2): flight/TIAN15/second -> flight/DAL15/second
  Cards[1].AboutCard (DAL15c2): TIAN15c1 -> DAL15c1
  Cards[2].Subject (c907): flight/TIAN15 -> flight/DAL15
kept, still naming TIAN15 (11):
  row.title: TIAN15's work
  flight.title: TIAN15's work
  flight.branch: flight/tian15
  flight.worktree: C:\repos\sharpastro\TianWen.DAL\.claude\worktrees\tian15
  legs[0].goal: leg first of TIAN15
  legs[0].report: DONE TIAN15 leg first
  legs[1].goal: leg second of TIAN15
  legs[1].report: DONE TIAN15 leg second
  cards[0].title: TIAN15 landed
  cards[1].title: TIAN15's leg second finished
  cards[2].title: node-wide card about TIAN15
exit 0
$ (again) TIAN1 DAL1
refused: <tmp>/data/archive/flights\TIAN1.json is missing
exit 2
$ (again) TIAN15 DAL15
refused: <tmp>/data/archive/flights\TIAN15.json is missing
exit 2
$ wrong repo, from a fresh copy: TIAN1 DAL1 tianwen
refused: <tmp>/wrongrepo/archive/flights\TIAN1.json's Repo is 'TianWen.DAL', not tianwen
exit 2
$ ls
DAL1.json
DAL15.json
TIAN1.json.pre-pil1818
TIAN15.json.pre-pil1818
$ a file already holding DAL1 (OTHER.json): TIAN1 DAL1
refused: <tmp>/held/archive/flights\OTHER.json already holds DAL1
exit 2
```

After, loaded by `FlightArchive` (a TIA flight of tianwen live, as on DE1):

```
archive <tmp>/data\archive\flights: 2 rows
  DAL15  repo TianWen.DAL  PR #16  landed 2026-12-12  branch flight/tian15  flight.code DAL15
    leg DAL15/first (Done)
    leg DAL15/second (Done)
    card DAL15c1  subject flight/DAL15  about -  targets [flight/DAL15]  IsHandledAbout=True
    card DAL15c2  subject flight/DAL15/second  about DAL15c1  targets []  IsHandledAbout=True
    card c907  subject flight/DAL15  about -  targets []  IsHandledAbout=True
    HighestFlightCard(DAL15) = 2
  DAL1  repo TianWen.DAL  PR #14  landed 2026-12-03  branch flight/tian1  flight.code DAL1
    leg DAL1/first (Done)
    leg DAL1/second (Done)
    card DAL1c1  subject flight/DAL1  about -  targets [flight/DAL1]  IsHandledAbout=True
    card DAL1c2  subject flight/DAL1/second  about DAL1c1  targets []  IsHandledAbout=True
    card c812  subject flight/DAL1  about -  targets []  IsHandledAbout=True
    HighestFlightCard(DAL1) = 2
HighestNodeWideCard = 907
Find(TIAN1) = none
Find(TIAN15) = none
Find(DAL1) = found
Find(DAL15) = found
PrefixFor("TianWen.DAL", [TIA2645 of tianwen], rows) = DAL
Next(prefix, 20, ...) = DAL20
PrefixFor("tianwen", [TIA2645 of tianwen], rows) = TIA
```

So after the patch the archive lists DAL1 and DAL15 with their legs and cards, no identifier field names a TIAN code
(a scan of every code, leg flight, card id, subject, about card and choice target found none), `HighestFlightCard` is 2
for each flight as before and `HighestNodeWideCard` stays 907, `PrefixFor("TianWen.DAL", ...)` gives DAL where it gave
TIAN, and a second run is refused. The Release build, `FlightCodeTests` and `FlightArchiveTests` pass. The live patch
cannot be checked from a plane: it is the controller's, by the steps above.
