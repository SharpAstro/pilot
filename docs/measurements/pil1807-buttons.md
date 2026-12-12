# PIL1807: frame time of the buttons whose label sits at the left

Best frame of 15 after 40 warm-up frames, the two screens alternating (the FrameTiming way), 1600x900, CPU-rendered. The before column is
DIR.Lib 11.138 (no production change); the after column is DIR.Lib 11.139 with the four buttons given their width as an argument. Home carries the Summary card and a machine table of 60 processes with an owner chip each; the Pull requests
page carries 180 PRs.

| Screen | before (DIR.Lib 11.138) | after (DIR.Lib 11.139) |
| --- | --- | --- |
| Home, Summary card, 60 owner chips | 1.8 ms | 1.8 ms |
| Pull requests page, 180 PRs | 15.2 ms | 14.7 ms |

Command (the capture variables are passed as `-e`; the test writes nothing without a folder):

```
cd src
dotnet test Pilot.Gui.Tests -c Release --filter FullyQualifiedName~ButtonWidthCaptureTests -e PILOT_BUTTON_CAPTURES=<folder outside the plane> -e PILOT_BUTTON_CAPTURE_TAG=before
```

The line is written to `<folder>/button-frame-times-<tag>.txt`. The after run uses tag `after`.

After (tag `after`, DIR.Lib 11.139.14591, same command, same machine): Home 1.8 ms, Pull requests 14.7 ms. No frame is slower; the centring is
resolved in the layout the same pass as before.
