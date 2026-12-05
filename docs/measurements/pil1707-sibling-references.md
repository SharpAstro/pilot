# PIL1707: the sibling references, before and after the one switch

`pil1707-sibling-references.ps1` lists the evaluated `ProjectReference` and `PackageReference` items of every
`src/*/*.csproj`, for Debug and Release and for `UseLocalSiblings` true, false and unset (a plane's default). It only
evaluates (`dotnet msbuild -getItem`): it compiles nothing, sibling or not. A ProjectReference is named by its full path
with the org root written `<org>`, so a main clone and a plane compare alike.

```powershell
pwsh -NoProfile -File docs/measurements/pil1707-sibling-references.ps1 -Out before.txt
# change the build files
pwsh -NoProfile -File docs/measurements/pil1707-sibling-references.ps1 -Out after.txt
```

## Result of this leg

Seven `UseLocal<X>` switches and nine per-project `SharpAstroRoot` probes became one `SharpAstroRoot` probe and one
`UseLocalSiblings` in `src/Directory.Build.props`. Run in a plane (so unset takes the packages, and true reaches the
clones five levels up): 10 projects, 60 evaluations, 408 items, and **the before and after files are identical** (empty
diff) for every project, configuration and switch value.

## Behaviour change

`UseLocalSiblings` unset in a main clone now turns on only when all eleven sibling project files exist (DIR.Lib,
DIR.Lib.Html, Console.Lib, SdlVulkan.Renderer, AppShell, LAN.Lib, Node.Lib, Node.Lib.Hosting, and Codecs' Png, Jpeg and
Webp). A main clone missing any one sibling clone now builds everything on packages; before, only the library whose clone
was missing did. `-p:UseLocalSiblings=true` and `false` still win.

# Leg 2: SiblingReference items, and the Debug twins move into the programs

Each sibling project/package pair in `src/*/*.csproj` became one `<SiblingReference Include="<package id>" [Repo="<repo>"] />`
line, converted by `src/Directory.Build.targets` (tianwen's converter and `SiblingDebugTwinIds` swap, tianwen #2645). The
same script, run in the same plane on the same 10 projects and 60 evaluations (450 items after, 408 before), differs only
by the twin move below. The converter blanks `Repo` and `Project` on the reference it makes (an empty metadata reads as
absent), so the script leaves those two out when they are empty; no other metadata differs, and a ProjectReference with
`UseLocalSiblings=true` is the same path as before in every project and configuration. Release, and Debug with
`UseLocalSiblings=true`, are identical before and after. The differences are all Debug with `UseLocalSiblings` false or
unset (`<` is before, `>` is after):

| Project | Debug items, packages |
| --- | --- |
| Pilot.Ui (library) | `< DIR.Lib.Debug`, `< Console.Lib.Debug`; `> DIR.Lib`, `> Console.Lib` (the plain ids, in every configuration) |
| Pilot.Gui, Pilot.Buddy | `> DIR.Lib`, `> SdlVulkan.Renderer`, `> Console.Lib` (each ExcludeAssets=all) and `> Console.Lib.Debug`; the program's own `DIR.Lib.Debug` and `SdlVulkan.Renderer.Debug` were already there |
| Pilot.Gui.Tests | `> DIR.Lib`, `> SdlVulkan.Renderer`, `> Console.Lib` (ExcludeAssets=all), `> DIR.Lib.Debug`, `> SdlVulkan.Renderer.Debug` (it took `Console.Lib.Debug` itself, through its own pair, and still does) |
| Pilot.Tui, Pilot.Cli | `> DIR.Lib`, `> Console.Lib` (ExcludeAssets=all) and `> DIR.Lib.Debug` (`Console.Lib.Debug` was already theirs) |
| Pilot.Node | `> DIR.Lib`, `> Console.Lib` (ExcludeAssets=all); `DIR.Lib.Debug` and `Console.Lib.Debug` were already its own |
| Pilot.Commands, Pilot.Contracts, Pilot.Node.Tests | no difference |

The Debug build on the packages (`dotnet build src/Pilot.slnx -c Debug -p:UseLocalSiblings=false`) gave 0 warnings and 0
errors before and after, and Pilot.Gui's `#if PILOT_DEBUG_INSPECTOR` wiring compiles. Pilot.Node.Tests takes no twin
list: its Debug build shows no MSB3277, CS0433 or CS1704.
