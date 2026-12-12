# PIL1780: Home's Queue, before and after

Home lists each queued flight on a row of its own with the reason on every row. The captures and the frame time below are of
that Home, before the grouped Queue; the next leg fills in "After" from the same scenarios (`HomeQueueCaptureTests`).

## Before

Job `j10131` (`pilot run --gui`, `HomeQueueCaptureTests`, CPU render, no display). Captures are in `docs/captures/pil1780/`, named
`home-<scenario>-<width>-<palette>-before.png`.

Scenarios:

- `two-groups`: nine flights on one node (SE1), five held at "71 % spent (the limit is 100 %)" and four at "98 % spent (the limit is 100 %)", one flight at high.
- `one-group`: six flights on one reason, one of them urgent.
- `mixed-reasons`: a start-gate hold, a wait for an Opus slot and a wait on a connected flight, with urgent, high and medium marks and one flight with no as-of time.
- `many-queued`: 20 flights, more than `HomeScreen.MaxChips` (12), on four reasons, so "and 8 more on the Flights page" shows.

Sizes: 760x640 and 1600x900. Palettes: `standard` (pilot's day palette, which is dark chrome) and `night` (the Night switch).
Pilot has no light palette.

What the captures show: a row per flight, the reason repeated on each row and cut with an ellipsis at 760 px, so the as-of time and the
tail of a long reason are hidden at the narrow size.

Frame time, a Home frame at 1600x900, best of alternating frames (`FrameTiming.BestFrameMsOf`, the helper `AdmissionViewsTests` also uses):

```
home queue: 60 queued 5.9 ms, none 2.2 ms
```

## After

Left for the next leg.
