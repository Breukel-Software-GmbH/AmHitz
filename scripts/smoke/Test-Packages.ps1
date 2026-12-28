<#
.SYNOPSIS
Packs all packages and uses them in new projects outside of this repository.

.DESCRIPTION
The projects see neither the source code nor the build files of this repository, only the packages. They are built for
every supported .NET version with warnings as errors. Then the server and the console program are started, and the
bundle for macOS is created. Everything happens in a temporary folder that is deleted at the end.
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "amhitz-smoke-$([Guid]::NewGuid().ToString('N'))"
$feed = Join-Path $work 'feed'
$version = '0.0.1-smoke'
$newerVersion = '0.0.2-smoke'
$formerPackages = $env:NUGET_PACKAGES
$server = $null

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args -join ' ') failed with exit code $LASTEXITCODE." }
}

function Assert-True([bool] $condition, [string] $message) {
    if (-not $condition) { throw $message }
    Write-Host "OK: $message"
}

# Only what an application would write itself: references to packages instead of projects.
function Copy-Sample([string] $name) {
    $target = Join-Path $work $name
    New-Item -ItemType Directory $target | Out-Null
    Get-ChildItem (Join-Path $root "samples/$name") -Exclude bin, obj, data, *.md | Copy-Item -Destination $target -Recurse
    $project = Join-Path $target "$name.csproj"
    $text = (Get-Content $project -Raw) -replace '<ProjectReference Include="[^"]*?([^"\\/]+)\.csproj"', "<PackageReference Include=`"`$1`" Version=`"$version`""
    if ($text -match 'ProjectReference') { throw "$name still refers to a project." }
    Set-Content $project $text -NoNewline
    return $target
}

try {
    New-Item -ItemType Directory $feed | Out-Null
    Invoke-Dotnet pack (Join-Path $root 'AmHitz.slnx') --configuration Release --output $feed "-p:Version=$version" --nologo --verbosity quiet
    $packages = @(Get-ChildItem $feed -Filter *.nupkg)
    $expected = @(Get-ChildItem (Join-Path $root 'src') -Directory).Count
    Assert-True ($packages.Count -eq $expected) "all $expected packages were created"

    # Published versions cannot be changed any more, so what they demand has to be right.
    foreach ($package in $packages) {
        $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            $entry = $archive.Entries | Where-Object FullName -Like '*.nuspec'
            $reader = [IO.StreamReader]::new($entry.Open())
            $nuspec = [xml] $reader.ReadToEnd()
            $reader.Dispose()
            $own = @($nuspec.GetElementsByTagName('dependency') | Where-Object id -Like 'AmHitz.*')
            $loose = @($own | Where-Object version -NE "[$version]")
            if ($loose) { throw "$($package.Name) accepts other versions of $($loose[0].id): $($loose[0].version)" }

            foreach ($library in $archive.Entries | Where-Object { $_.FullName -Like 'lib/*.dll' -and $_.Name -notlike '*.resources.dll' }) {
                $content = [IO.MemoryStream]::new()
                $stream = $library.Open()
                $stream.CopyTo($content)
                $stream.Dispose()
                $content.Position = 0
                $image = [Reflection.PortableExecutable.PEReader]::new($content)
                $symbols = @($image.ReadDebugDirectory() | Where-Object Type -EQ 'EmbeddedPortablePdb')
                $image.Dispose()
                if (-not $symbols) { throw "$($package.Name) has no symbols for $($library.FullName)." }
            }
        }
        finally {
            $archive.Dispose()
        }
    }
    Assert-True $true 'the packages demand each other in the same version and contain symbols'

    # A package cache of its own: the version is always the same, and an old one must never be used.
    $env:NUGET_PACKAGES = Join-Path $work 'packages'
    Set-Content (Join-Path $work 'nuget.config') @"
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="AmHitz.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
    Set-Content (Join-Path $work 'Directory.Build.props') @'
<Project>
  <PropertyGroup>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <EnableWindowsTargeting>true</EnableWindowsTargeting>
  </PropertyGroup>
</Project>
'@
    Copy-Item (Join-Path $root 'global.json') $work

    $web = Copy-Sample 'AmHitz.Sample.Web'
    $shell = Copy-Sample 'AmHitz.Sample.Shell'

    $console = Join-Path $work 'Console'
    New-Item -ItemType Directory $console | Out-Null
    $platform = $IsWindows ? 'Windows' : 'Mac'
    $framework = $IsWindows ? '-windows10.0.19041.0' : ''
    $protector = $IsWindows ? 'DpapiTokenProtector()' : 'KeychainTokenProtector(options.AppId)'
    Set-Content (Join-Path $console 'Console.csproj') @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0$framework</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="AmHitz.Client.$platform" Version="$version" />
    <PackageReference Include="AmHitz.Client.Terminal" Version="$version" />
  </ItemGroup>
</Project>
"@
    Set-Content (Join-Path $console 'Program.cs') @"
using AmHitz.Client;
using AmHitz.Client.$platform;
using AmHitz.Client.Terminal;

var options = new ClientOptions { AppId = "smoke.test", AppName = "Smoke Test" };
return await TerminalClient.RunAsync(args, options, new ${platform}PrintOutput(), new $protector);
"@

    # Only one package updated: without the setting from the guide this would be no more than a warning.
    foreach ($name in 'AmHitz.Contracts', 'AmHitz.Server') {
        Invoke-Dotnet pack (Join-Path $root "src/$name") --configuration Release --output $feed "-p:Version=$newerVersion" --nologo --verbosity quiet
    }
    $mixed = Join-Path $work 'Mixed'
    New-Item -ItemType Directory $mixed | Out-Null
    $guide = Get-Content (Join-Path $root 'docs/how-to/add-printing.md') -Raw
    $setting = [regex]::Match($guide, '<WarningsAsErrors>.*?</WarningsAsErrors>').Value
    Set-Content (Join-Path $mixed 'Mixed.csproj') @"
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    $setting
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="AmHitz.Server" Version="$newerVersion" />
    <PackageReference Include="AmHitz.Server.PdfPig" Version="$version" />
  </ItemGroup>
</Project>
"@
    $output = (& dotnet restore $mixed) -join "`n"
    Assert-True ($LASTEXITCODE -ne 0 -and $output -match 'error NU1608') 'different versions of the packages are refused with the setting from the guide'

    foreach ($net in '10.0', '11.0') {
        # Packages of Microsoft follow the .NET version.
        $project = Join-Path $web 'AmHitz.Sample.Web.csproj'
        $text = (Get-Content $project -Raw) -replace '<TargetFramework>[^<]*<', "<TargetFramework>net$net<"
        $text = $text -replace '(EntityFrameworkCore\.Sqlite")(?: Version="[^"]*")?', "`$1 Version=`"$net.*`""
        Set-Content $project $text -NoNewline
        $project = Join-Path $console 'Console.csproj'
        Set-Content $project ((Get-Content $project -Raw) -replace 'net1\d\.0', "net$net") -NoNewline
        $project = Join-Path $shell 'AmHitz.Sample.Shell.csproj'
        Set-Content $project ((Get-Content $project -Raw) -replace 'net1\d\.0', "net$net") -NoNewline

        Invoke-Dotnet build $web --nologo --verbosity quiet
        Invoke-Dotnet build $console --nologo --verbosity quiet
        Invoke-Dotnet build $shell --framework "net$net$framework" --nologo --verbosity quiet
        Assert-True (Test-Path (Join-Path $shell "bin/Debug/net$net$framework/AmHitz.Sample.Shell.dll")) "server, console program and shell build with .NET $net"

        $help = (& dotnet run --project $console --no-build -- --help) -join "`n"
        Assert-True ($LASTEXITCODE -eq 0 -and $help -match 'AMHITZ_SERVER' -and $help -match 'Smoke Test') "the console program starts with .NET $net"

        $port = 20000 + (Get-Random -Maximum 20000)
        $log = Join-Path $work "server-$net.log"
        $server = Start-Process dotnet -PassThru -WorkingDirectory $web -RedirectStandardOutput $log -RedirectStandardError "$log.err" -ArgumentList @(
            (Join-Path $web "bin/Debug/net$net/AmHitz.Sample.Web.dll"), '--Port', $port, '--DataDirectory', (Join-Path $work "data-$net"))
        $page = $null
        for ($i = 0; $i -lt 60 -and -not $page -and -not $server.HasExited; $i++) {
            Start-Sleep -Milliseconds 500
            try { $page = Invoke-WebRequest "http://localhost:$port/" -TimeoutSec 5 } catch { Write-Verbose $_ }
        }
        if (-not $page) { Get-Content $log, "$log.err" | Write-Host }
        Assert-True ($null -ne $page -and $page.Content -match 'AmHitz sample') "the server answers with .NET $net"

        # The contract of the package, seen from outside: version for clients, no access without sign-in.
        $refused = Invoke-WebRequest "http://localhost:$port/amhitz/print/targets" -SkipHttpErrorCheck -TimeoutSec 5
        Assert-True ($refused.StatusCode -eq 401) "the user endpoints refuse strangers with .NET $net"
        Stop-Process -Id $server.Id -Force
        $server.WaitForExit()
        $server = $null
    }

    Invoke-Dotnet publish $shell --framework net11.0 --runtime osx-arm64 --self-contained "-p:PublishSingleFile=true" --output (Join-Path $work 'bundle/publish') --nologo --verbosity quiet
    $bundle = Join-Path $work 'bundle/AmHitz Sample.app'
    Assert-True (Test-Path (Join-Path $bundle 'Contents/Info.plist')) 'the package creates the bundle for macOS'
    if ($IsMacOS) {
        & plutil -lint (Join-Path $bundle 'Contents/Info.plist')
        Assert-True ($LASTEXITCODE -eq 0) 'Info.plist is valid'
        & codesign --verify --strict $bundle
        Assert-True ($LASTEXITCODE -eq 0) 'the bundle is signed'
    }
}
finally {
    if ($server -and -not $server.HasExited) {
        Stop-Process -Id $server.Id -Force
        $server.WaitForExit()
    }
    $env:NUGET_PACKAGES = $formerPackages

    # A build server of the smoke test could still hold files; what remains is only in the temporary folder.
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
