# Captures

No capture is kept under `docs`: the 648 that were here made 40 MB of the repo by 2026-12-24, and stay in every clone's history once committed. A test
(`NoCommittedPicturesTests`) refuses a new picture under `docs`, except in `docs/designs`, whose renders stay: other nodes read a design from them.

- **A flight's captures** are recorded on the leg (`pilot artifact <path> <title>`). The node keeps a copy and shows them in the flight's PR, under
  Captures, when it opens or updates it. One recorded before the node did that goes up too, at the flight's next push.
- **A PR made by hand** gets them from gh 2.99 or newer: `gh pr edit <number> --attach before.png --attach after.png`. A body that names a file, as in
  `![before](./before.png)`, has GitHub's link put in that place.
- **The pictures that were here** are in git's history. A folder or file named `pil<number>` is named after its flight or its issue, not always a PR, and
  many pictures had no folder of their own. `git log --diff-filter=D -- docs/captures` finds the commit that took them out, and the one before it holds them.

What is left here is text: `pilot-tui` cell dumps and frame times.
