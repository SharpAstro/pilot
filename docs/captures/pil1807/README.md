# PIL1807: before and after captures

Before: DIR.Lib 11.138, the label at the left of the width it was given. After: DIR.Lib 11.139.14591 (Builder.Button width: and fill:), the label
centred. Each pair is a PNG in Standard and Night at 720 and 1600 wide, and a pilot-tui cell dump (`.txt`) at the same two widths.

In pilot-tui the three labels that were cut at 19 and 8 cells ("Refresh · one summary call", "Refresh · ~8.21k tokens", "Refreshing…") now show whole: the
Summary button is 240 units (30 cells) wide and the Pull requests Refresh 120 (15 cells). The "?" stays square (28 x 28). Frame times are in
`docs/measurements/pil1807-buttons.md`.

| Button | before | after |
| --- | --- | --- |
| Summary card, Refresh | `summary-up-<720|1600>-<standard|night>-before.png`, `summary-up-<720|1600>-before.txt` | `summary-up-<720|1600>-<standard|night>-after.png`, `summary-up-<720|1600>-after.txt` |
| Summary card, Refresh with the cost | `summary-cost-<720|1600>-<standard|night>-before.png`, `summary-cost-<720|1600>-before.txt` | `summary-cost-<720|1600>-<standard|night>-after.png`, `summary-cost-<720|1600>-after.txt` |
| Summary card, Refresh with the tokens | `summary-tokens-<720|1600>-<standard|night>-before.png`, `summary-tokens-<720|1600>-before.txt` | `summary-tokens-<720|1600>-<standard|night>-after.png`, `summary-tokens-<720|1600>-after.txt` |
| Summary card, Refresh, one call | `summary-call-<720|1600>-<standard|night>-before.png`, `summary-call-<720|1600>-before.txt` | `summary-call-<720|1600>-<standard|night>-after.png`, `summary-call-<720|1600>-after.txt` |
| Summary card, Refreshing… | `summary-running-<720|1600>-<standard|night>-before.png`, `summary-running-<720|1600>-before.txt` | `summary-running-<720|1600>-<standard|night>-after.png`, `summary-running-<720|1600>-after.txt` |
| Summary card, disabled (watch only) | `summary-watchonly-<720|1600>-<standard|night>-before.png`, `summary-watchonly-<720|1600>-before.txt` | `summary-watchonly-<720|1600>-<standard|night>-after.png`, `summary-watchonly-<720|1600>-after.txt` |
| Pull requests, Refresh | `prs-refresh-<720|1600>-<standard|night>-before.png`, `prs-refresh-<720|1600>-before.txt` | `prs-refresh-<720|1600>-<standard|night>-after.png`, `prs-refresh-<720|1600>-after.txt` |
| Pull requests, Refreshing… | `prs-refreshing-<720|1600>-<standard|night>-before.png`, `prs-refreshing-<720|1600>-before.txt` | `prs-refreshing-<720|1600>-<standard|night>-after.png`, `prs-refreshing-<720|1600>-after.txt` |
| Header, About "?" | `about-header-<720|1600>-<standard|night>-before.png`, `about-header-<720|1600>-before.txt` | `about-header-<720|1600>-<standard|night>-after.png`, `about-header-<720|1600>-after.txt` |
| Home, process-owner chips | `owner-chips-<720|1600>-<standard|night>-before.png`, `owner-chips-<720|1600>-before.txt` | `owner-chips-<720|1600>-<standard|night>-after.png`, `owner-chips-<720|1600>-after.txt` |
