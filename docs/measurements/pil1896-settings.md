# PIL1896: the Settings page, before

The captures named here are no longer in the repo; `docs/captures/README.md` says where they are.

Measured by `SettingsPageCaptureTests` (Pilot.Gui.Tests), which builds one row per line of the node's own
`setting-keys.txt` (82 rows, each at its default, nothing saved) and renders the page on the CPU.

| Page | Rows | Size | Best frame |
|---|---|---|---|
| Settings, before the leg | 82 | 1600x900 | 6.9 ms |

Best of 15 frames after 40 warm-up frames, in the Standard palette. Later legs of the flight compare against this.
The captures are `docs/captures/pil1896/settings-all-<width>-<palette>-before.png`.

## After the row-fixes leg

| Page | Rows | Size | Best frame |
|---|---|---|---|
| Settings, before the leg | 82 | 1600x900 | 6.9 ms |
| Settings, after the row-fixes leg | 82 | 1600x900 | 13.4 ms |

Same method (`SettingsRowFixesTests.TheFrameTimeAfterIsRecorded`: best of 15 frames after 40 warm-up frames, Standard palette). Every description is now a
wrapped run of words instead of one cut text leaf, so the full list has several hundred more leaves; the frame is still under one 60 Hz frame (16.7 ms)
and far under the test's budget. The captures are `docs/captures/pil1896/settings-all-<width>-<palette>-after.png`, and
`cat-ok-*` / `cat-refused-*` show the Desktop cat section without and with the refused-save line.

## After the groups-page leg

Measured again on the merged head once the test read the node's table by its columns (the first numbers, 14.3 ms and 0.9 ms, were of rows whose one
choice was `needed=False`). Each test ran in a process of its own on a quiet machine (`pilot run --alone --local`): run side by side, as the test
project does by default, the same page reads 30 ms.

| Page | Rows | Size | Best frame |
|---|---|---|---|
| Settings, one list (a node that sends no groups) | 83 | 1600x900 | 15.8 ms |
| Settings, groups page, every group open | 83 | 1600x900 | 17.7 ms |
| Settings, groups page, all groups folded | 83 | 1600x900 | 2.0 ms |

`SettingsPageCaptureTests.TheFrameTimeOfTheSettingsPageWithAllRowsIsRecorded` and
`SettingsGroupsCaptureTests.TheFrameTimeWithEveryGroupOpenAndWithAllFoldedIsRecorded`: best of 15 frames after 40 warm-up frames, Standard palette. Compare
these three with each other; the 6.9 ms and 13.4 ms above are of another day's machine and were not taken alone.

- Every group open is the most the page can draw: the node's real settings in their ten groups with the conditions taken off, so no row is hidden. The
  headings and the jump list cost about 2 ms over the one list, and the whole is **just over one 60 Hz frame (16.7 ms)**. A frame is drawn when something changes, not all the time.
- What costs is the rows, not the groups: each description is a wrapped run of words since the row-fixes leg. A folded group builds no rows and a hidden
  setting is not built, so the page as it opens (This machine alone) is far nearer the folded number.

The captures are `docs/captures/pil1896/settings-<state>-<width>-<palette>.png` (states: folded, open, searched-hidden, cloud-off, cloud-on-missing,
cloud-on-complete) and the terminal frames `settings-terminal-<columns>-<folded|open>.txt`.
