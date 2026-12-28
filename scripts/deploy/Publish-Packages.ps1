<#
.SYNOPSIS
Publishes the packages of a folder on nuget.org, but only exactly those that manifest.json describes.

.DESCRIPTION
A version cannot be replaced. That is why the script first compares everything that nuget.org already has with the packages
of the folder. After an interruption, the same packages can be published again and only the missing ones are sent. Packages
of another build with the same version are refused before anything is sent.

The key is in the environment variable NUGET_KEY.

.PARAMETER GetPublished
Gets id, version and path, loads the published package to that path and returns whether it exists. Replaced in tests.

.PARAMETER Push
Gets the path of a package and publishes it. Replaced in tests.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Folder,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Commit,
    [scriptblock] $GetPublished = {
        param($id, $version, $path)
        $name = $id.ToLowerInvariant()
        $number = $version.ToLowerInvariant()
        $response = Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$name/$number/$name.$number.nupkg" `
            -OutFile $path -PassThru -SkipHttpErrorCheck -MaximumRetryCount 3 -RetryIntervalSec 5
        if ($response.StatusCode -notin 200, 404) { throw "nuget.org answers with $($response.StatusCode) for $id." }
        $response.StatusCode -eq 200
    },
    [scriptblock] $Push = {
        param($path)
        # Without --skip-duplicate: what nuget.org has but does not show yet could not be compared.
        & dotnet nuget push $path --api-key $env:NUGET_KEY --source https://api.nuget.org/v3/index.json | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "$(Split-Path $path -Leaf) was not published. If it already exists there, wait until nuget.org shows it and run the failed job again."
        }
    }
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.ZipFile

# nuget.org adds its signature to every package, so the files themselves always differ.
function Get-PackageContent([string] $path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        ($zip.Entries | Where-Object FullName -CNE '.signature.p7s' | ForEach-Object {
            $stream = $_.Open()
            try { "$($_.FullName) $([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)))" }
            finally { $stream.Dispose() }
        } | Sort-Object -CaseSensitive) -join "`n"
    }
    finally { $zip.Dispose() }
}

$manifest = Get-Content (Join-Path $Folder 'manifest.json') -Raw | ConvertFrom-Json
if ($manifest.commit -cne $Commit) { throw "The packages were built from commit $($manifest.commit), not from $Commit." }
if ($manifest.version -cne $Version) { throw "The packages have the version $($manifest.version), not $Version." }

$found = @(Get-ChildItem $Folder -Filter *.nupkg | ForEach-Object Name | Sort-Object)
$expected = @($manifest.packages | ForEach-Object file | Sort-Object)
if (($found -join '|') -cne ($expected -join '|')) { throw "The folder does not contain exactly the packages of the manifest: $found" }
foreach ($package in $manifest.packages) {
    if ((Get-FileHash (Join-Path $Folder $package.file) -Algorithm SHA256).Hash -ne $package.sha256) {
        throw "$($package.file) has changed since it was checked."
    }
}

$work = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "amhitz-publish-$([Guid]::NewGuid().ToString('N'))")).FullName
try {
    $missing = foreach ($package in $manifest.packages) {
        $path = Join-Path $Folder $package.file
        $published = Join-Path $work $package.file
        if (-not (& $GetPublished $package.id $Version $published)) {
            $path
        }
        elseif ((Get-PackageContent $published) -cne (Get-PackageContent $path)) {
            throw "nuget.org already has $($package.id) $Version from another build. Nothing was published; use a new version."
        }
        else {
            Write-Host "$($package.id) $Version is already published."
        }
    }
    foreach ($path in $missing) { & $Push $path }
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
