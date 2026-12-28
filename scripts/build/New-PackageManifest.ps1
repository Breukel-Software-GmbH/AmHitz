<#
.SYNOPSIS
Writes manifest.json next to the packages: commit, version and the checksum of every package.

.DESCRIPTION
Publish-Packages.ps1 publishes only what this file describes. The output is a table for the person who checks the packages.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Commit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$packages = @(Get-ChildItem $Folder -Filter *.nupkg | Sort-Object Name | ForEach-Object {
    if (-not $_.Name.EndsWith(".$Version.nupkg")) { throw "$($_.Name) does not have the version $Version." }
    [ordered]@{
        id = $_.Name.Substring(0, $_.Name.Length - ".$Version.nupkg".Length)
        file = $_.Name
        sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash
    }
})
if ($packages.Count -eq 0) { throw "There are no packages in $Folder." }

[ordered]@{ commit = $Commit; version = $Version; packages = $packages } | ConvertTo-Json -Depth 3 |
    Set-Content (Join-Path $Folder 'manifest.json')

"Version ``$Version`` from commit ``$Commit``"
''
'| Package | SHA-256 |'
'|---|---|'
$packages | ForEach-Object { "| $($_.id) | ``$($_.sha256)`` |" }
