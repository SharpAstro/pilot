# PIL1896: the Settings page, before

Measured by `SettingsPageCaptureTests` (Pilot.Gui.Tests), which builds one row per line of the node's own
`setting-keys.txt` (82 rows, each at its default, nothing saved) and renders the page on the CPU.

| Page | Rows | Size | Best frame |
|---|---|---|---|
| Settings, before the leg | 82 | 1600x900 | 6.9 ms |

Best of 15 frames after 40 warm-up frames, in the Standard palette. Later legs of the flight compare against this.
The captures are `docs/captures/pil1896/settings-all-<width>-<palette>-before.png`.
