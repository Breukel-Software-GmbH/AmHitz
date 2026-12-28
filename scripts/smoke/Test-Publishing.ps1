<#
.SYNOPSIS
Tests the rules for publishing with small made-up packages. Nothing leaves this computer.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.ZipFile

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$work = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "amhitz-publishing-$([Guid]::NewGuid().ToString('N'))")).FullName
$gallery = (New-Item -ItemType Directory (Join-Path $work 'gallery')).FullName
$version = '1.0.0-test.1'
$state = @{ Pushed = @(); FailsAt = '' }

function Add-Entry([string] $path, [string] $name, [string] $text) {
    $zip = [IO.Compression.ZipFile]::Open($path, 'Update')
    try {
        $writer = [IO.StreamWriter]::new($zip.CreateEntry($name).Open())
        $writer.Write($text)
        $writer.Dispose()
    }
    finally { $zip.Dispose() }
}

function New-Build([string] $name, [string] $content) {
    $folder = (New-Item -ItemType Directory (Join-Path $work $name)).FullName
    foreach ($id in 'Example.A', 'Example.B') { Add-Entry (Join-Path $folder "$id.$version.nupkg") 'lib/example.dll' "$id $content" }
    & (Join-Path $root 'scripts/build/New-PackageManifest.ps1') -Folder $folder -Version $version -Commit $name | Out-Null
    return $folder
}

function Publish([string] $folder, [string] $commit = (Split-Path $folder -Leaf)) {
    $state.Pushed = @()
    & (Join-Path $root 'scripts/deploy/Publish-Packages.ps1') -Folder $folder -Version $version -Commit $commit -GetPublished {
        param($id, $number, $path)
        $published = Join-Path $gallery "$id.$number.nupkg"
        if (Test-Path $published) { Copy-Item $published $path }
        Test-Path $published
    } -Push {
        param($path)
        $file = Split-Path $path -Leaf
        if ($state.FailsAt -and $file.StartsWith($state.FailsAt)) { throw 'connection lost' }
        Copy-Item $path $gallery
        Add-Entry (Join-Path $gallery $file) '.signature.p7s' 'signature of the gallery'
        $state.Pushed += $file
    }
}

function Assert-Pushed([string[]] $ids, [string] $message) {
    $expected = @($ids | ForEach-Object { "$_.$version.nupkg" })
    if (($state.Pushed -join '|') -cne ($expected -join '|')) { throw "Failed: $message. Published: $($state.Pushed)" }
    Write-Host "OK: $message"
}

function Assert-Refused([scriptblock] $action, [string] $pattern, [string] $message) {
    $problem = $null
    try { & $action } catch { $problem = "$_" }
    if ($problem -notmatch $pattern) { throw "Failed: $message. Error: $problem" }
    Write-Host "OK: $message"
}

try {
    $first = New-Build 'first' 'one'
    $second = New-Build 'second' 'two'

    $state.FailsAt = 'Example.B'
    Assert-Refused { Publish $first } 'connection lost' 'an interruption is reported'
    Assert-Pushed 'Example.A' 'the first package has arrived before the interruption'
    $state.FailsAt = ''

    Assert-Refused { Publish $second } 'another build' 'a build with other content is refused after an interruption'
    Assert-Pushed @() 'nothing of the other build was published'

    Publish $first
    Assert-Pushed 'Example.B' 'the same packages complete the version'
    Publish $first
    Assert-Pushed @() 'a complete version is left alone'

    Assert-Refused { Publish $first 'other' } 'commit' 'packages of another commit are refused'
    $changed = New-Build 'changed' 'three'
    Add-Entry (Join-Path $changed "Example.A.$version.nupkg") 'added.txt' 'x'
    Assert-Refused { Publish $changed } 'has changed' 'a package that was changed after the check is refused'
    $additional = New-Build 'additional' 'four'
    Copy-Item (Join-Path $additional "Example.A.$version.nupkg") (Join-Path $additional "Example.C.$version.nupkg")
    Assert-Refused { Publish $additional } 'exactly the packages' 'an additional package is refused'
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
