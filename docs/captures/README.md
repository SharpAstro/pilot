# Captures

No picture is kept in the repo: the 632 that were here made 40 MB of it by 2026-12-24, and stay in every clone's history once committed. A test
(`NoCommittedPicturesTests`) refuses a new one.

- **A flight's captures** are recorded on the leg (`pilot artifact <path> <title>`). The node keeps a copy and shows them in the flight's PR, under
  Captures, when it opens or updates it.
- **A PR made by hand** gets them from gh 2.99 or newer: `gh pr edit <number> --attach before.png --attach after.png`. A body that names a file, as in
  `![before](./before.png)`, has GitHub's link put in that place.
- **The pictures that were here** are shown in, or were committed by, the PR each folder is named after. A page of `docs/measurements` that names one means that PR.

What is left here is text: `pilot-tui` cell dumps and frame times.
