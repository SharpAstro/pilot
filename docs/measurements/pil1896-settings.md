# PIL1896: the Settings page, before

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

| Page | Rows | Size | Best frame |
|---|---|---|---|
| Settings, before the flight | 82 | 1600x900 | 6.9 ms |
| Settings, after the row-fixes leg | 82 | 1600x900 | 13.4 ms |
| Settings, groups page, every group open | 83 | 1600x900 | 14.3 ms |
| Settings, groups page, all groups folded | 83 | 1600x900 | 0.9 ms |

Same method (`SettingsGroupsCaptureTests.TheFrameTimeWithEveryGroupOpenAndWithAllFoldedIsRecorded`: best of 15 frames after 40 warm-up frames, Standard
palette): the node's 80 real settings dealt into five groups, plus the Setup, Notifications and Grants sections. With every group open the page costs
about one headings' worth more than after the row-fixes leg, still under one 60 Hz frame (16.7 ms). A folded group builds no rows, so with the default
folds a person draws a frame in under a millisecond. Hidden settings are not built either. The captures are `docs/captures/pil1896/settings-<state>-<width>-<palette>.png`
(states: folded, open, searched-hidden, cloud-off, cloud-on-missing, cloud-on-complete) and the terminal frames `settings-terminal-<columns>-<folded|open>.txt`.
