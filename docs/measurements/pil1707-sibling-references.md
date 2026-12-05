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
