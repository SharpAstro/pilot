# Writes the evaluated ProjectReference and PackageReference items of every src project, for Debug and Release and for
# UseLocalSiblings true, false and unset (a plane's default), one sorted line each. It only evaluates (dotnet msbuild
# -getItem): it compiles nothing, sibling or not. Capture before and after a build-file change and diff the two files.
#
#   pwsh -NoProfile -File docs/measurements/pil1707-sibling-references.ps1 -Out <file>
param(
    [Parameter(Mandatory = $true)][string]$Out
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

# The org root: the nearest folder above the repo that holds the DIR.Lib clone (a plane is five levels under it).
$org = $null
for ($d = Split-Path $repo -Parent; $d; $d = Split-Path $d -Parent) {
    if (Test-Path (Join-Path $d 'DIR.Lib')) { $org = $d; break }
}
if (-not $org) { throw "no org root with a DIR.Lib clone above $repo" }
$org = $org.TrimEnd('\')

$skip = @('DefiningProjectDirectory', 'DefiningProjectExtension', 'DefiningProjectFullPath', 'DefiningProjectName',
    'FullPath', 'RootDir', 'Directory', 'RelativeDir', 'Filename', 'Extension', 'RecursiveDir', 'Identity',
    'ModifiedTime', 'CreatedTime', 'AccessedTime')

$lines = [System.Collections.Generic.List[string]]::new()
$projects = Get-ChildItem (Join-Path $repo 'src') -Directory | ForEach-Object { Get-ChildItem $_.FullName -Filter *.csproj } | Sort-Object FullName
$evaluations = 0
foreach ($p in $projects) {
    foreach ($config in 'Debug', 'Release') {
        foreach ($switch in 'true', 'false', 'unset') {
            $argList = @('msbuild', $p.FullName, '-getItem:ProjectReference', '-getItem:PackageReference', "-p:Configuration=$config", '-nologo')
            if ($switch -ne 'unset') { $argList += "-p:UseLocalSiblings=$switch" }
            $json = & dotnet @argList
            if ($LASTEXITCODE -ne 0) { throw "evaluation failed: $($p.Name) $config $switch`n$json" }
            $evaluations++
            $items = ($json -join "`n" | ConvertFrom-Json).Items
            foreach ($type in 'ProjectReference', 'PackageReference') {
                foreach ($item in @($items.$type)) {
                    if ($null -eq $item) { continue }
                    $id = if ($type -eq 'ProjectReference') { $item.FullPath } else { $item.Identity }
                    if ($type -eq 'ProjectReference' -and $id.StartsWith($org, [StringComparison]::OrdinalIgnoreCase)) {
                        $id = '<org>' + $id.Substring($org.Length)
                    }
                    # The SiblingReference converter (src/Directory.Build.targets) blanks Repo and Project on the item it
                    # makes: an empty value reads as absent, so it is left out here as well, and a real value would show.
                    $meta = $item.PSObject.Properties | Where-Object { $skip -notcontains $_.Name -and -not ($_.Name -in 'Repo', 'Project' -and [string]::IsNullOrEmpty($_.Value)) } |
                        Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" }
                    $lines.Add((@($p.Name, $config, $switch, $type, $id) + @($meta) | ForEach-Object { "$_" }) -join "`t")
                }
            }
        }
    }
}
$sorted = $lines | Sort-Object -CaseSensitive -Unique:$false
Set-Content -Path $Out -Value $sorted -Encoding utf8
Write-Host "$($projects.Count) projects, $evaluations evaluations, $($lines.Count) items -> $Out"
