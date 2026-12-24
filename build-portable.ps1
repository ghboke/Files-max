param(
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64',
    [string]$OutputDir = '',
    [string]$DotnetDir = '',
    [int]$MaxCpuCount = 8
)

$ErrorActionPreference = 'Stop'
[System.Diagnostics.Process]::GetCurrentProcess().PriorityClass = 'BelowNormal'

$repoRoot = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "Files-Max-Portable-$Platform"
}

# 1. Locate .NET 10 SDK
if (-not [string]::IsNullOrWhiteSpace($DotnetDir)) {
    $env:DOTNET_ROOT = $DotnetDir
    $env:PATH = "$DotnetDir;$env:PATH"
}

$dotnetExe = (Get-Command dotnet -ErrorAction SilentlyContinue)?.Source
$hasNet10Sdk = $false
if ($dotnetExe) {
    $sdks = & $dotnetExe --list-sdks 2>$null
    if ($sdks -match '^10\.') { $hasNet10Sdk = $true }
}

if (-not $hasNet10Sdk) {
    $localSdk = Join-Path $repoRoot 'artifacts\dotnet-sdk'
    if (-not (Test-Path (Join-Path $localSdk 'dotnet.exe'))) {
        Write-Host "[Build] Installing portable .NET 10 SDK to $localSdk ..."
        New-Item -ItemType Directory -Force -Path $localSdk | Out-Null
        $installer = Join-Path $localSdk 'dotnet-install.ps1'
        Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer
        & $installer -Channel 10.0 -InstallDir $localSdk -NoPath
    }
    $env:DOTNET_ROOT = $localSdk
    $env:PATH = "$localSdk;$env:PATH"
}

# 2. Enter Visual Studio DevShell (for MSVC cl.exe / link.exe / NativeAOT)
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe not found. Please install Visual Studio or VS Build Tools with C++ x64 build tools."
}
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ([string]::IsNullOrWhiteSpace($vsPath)) {
    throw "Visual Studio with MSVC C++ tools not found."
}
Import-Module (Join-Path $vsPath 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vsPath -SkipAutomaticLocation -DevCmdArguments "-arch=$Platform -host_arch=x64" | Out-Null

# 3. Restore NuGet packages
Write-Host "[Build] Restoring NuGet packages..."
dotnet msbuild (Join-Path $repoRoot 'Files.slnx') -t:Restore -m:$MaxCpuCount -p:Platform=$Platform -p:Configuration=$Configuration -p:PublishReadyToRun=true -v:quiet -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw "NuGet restore failed ($LASTEXITCODE)" }

# 4. Build Files.App.Launcher.exe (C++)
Write-Host "[Build] Building Files.App.Launcher.exe..."
$wilPkg = Get-ChildItem "$env:USERPROFILE\.nuget\packages\microsoft.windows.implementationlibrary" -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
if (-not $wilPkg) {
    throw "Microsoft.Windows.ImplementationLibrary NuGet package not found in cache."
}
$winSdkVer = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\Include" | Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty Name
$wilInc = Join-Path $wilPkg.FullName 'include'
$cppwinrtInc = "${env:ProgramFiles(x86)}\Windows Kits\10\Include\$winSdkVer\cppwinrt"
$launcherOutDir = Join-Path $repoRoot "artifacts\$Configuration\$Platform\Files.App.Launcher"
New-Item -ItemType Directory -Force -Path $launcherOutDir | Out-Null
$launcherExe = Join-Path $launcherOutDir 'Files.App.Launcher.exe'

cl.exe /nologo /std:c++20 /O2 /MT /EHsc /W3 /DUNICODE /D_UNICODE /DNDEBUG /D_SILENCE_EXPERIMENTAL_COROUTINE_DEPRECATION_WARNINGS `
    /I"$wilInc" /I"$cppwinrtInc" /I"$(Join-Path $repoRoot 'src\Files.App.Launcher')" `
    "$(Join-Path $repoRoot 'src\Files.App.Launcher\FilesLauncher.cpp')" `
    "$(Join-Path $repoRoot 'src\Files.App.Launcher\OpenInFolder.cpp')" `
    /Fo"$launcherOutDir\\" /Fe"$launcherExe" `
    /link /SUBSYSTEM:WINDOWS /OPT:REF /OPT:ICF shell32.lib advapi32.lib ole32.lib oleaut32.lib propsys.lib user32.lib uuid.lib dwmapi.lib windowsapp.lib
if ($LASTEXITCODE -ne 0) { throw "Files.App.Launcher build failed ($LASTEXITCODE)" }

Copy-Item $launcherExe (Join-Path $repoRoot 'src\Files.App\Assets\FilesOpenDialog\Files.App.Launcher.exe') -Force

# 5. Build Files.App (NativeAOT + MSIX)
Write-Host "[Build] Building Files.App ($Configuration $Platform)..."
$appxPkgDir = Join-Path $repoRoot 'artifacts\AppxPackages\'
dotnet msbuild (Join-Path $repoRoot 'src\Files.App\Files.App.csproj') -t:Build -m:$MaxCpuCount `
    -p:Configuration=$Configuration `
    -p:Platform=$Platform `
    -p:AppxBundle=Never `
    -p:GenerateAppxPackageOnBuild=true `
    -p:UapAppxPackageBuildMode=SideloadOnly `
    -p:AppxPackageSigningEnabled=false `
    -p:AppxPackageDir="$appxPkgDir" `
    -v:quiet -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw "Files.App build failed ($LASTEXITCODE)" }

# 6. Assemble Portable Package
$msix = Get-ChildItem -Path $appxPkgDir -Recurse -Filter "Files.App_*_$Platform.msix" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msix) { throw "Built MSIX not found under $appxPkgDir" }

$makeappx = "${env:ProgramFiles(x86)}\Windows Kits\10\bin\$winSdkVer\x64\makeappx.exe"
$appOutDir = Join-Path $OutputDir 'app'
$depOutDir = Join-Path $OutputDir 'Dependencies'
$scriptsOutDir = Join-Path $OutputDir 'scripts'
New-Item -ItemType Directory -Force -Path $appOutDir, $depOutDir, $scriptsOutDir | Out-Null

Write-Host "[Build] Unpacking MSIX to $appOutDir ..."
& $makeappx unpack /p $msix.FullName /d $appOutDir /o | Select-Object -Last 5
if ($LASTEXITCODE -ne 0) { throw "makeappx unpack failed ($LASTEXITCODE)" }

$srcDepDir = Join-Path $msix.DirectoryName "Dependencies\$Platform"
if (Test-Path $srcDepDir) {
    Copy-Item -Path (Join-Path $srcDepDir '*') -Destination $depOutDir -Force
}

$portableTemplateDir = Join-Path $repoRoot 'portable'
Copy-Item -Path (Join-Path $portableTemplateDir '*.bat') -Destination $OutputDir -Force
Copy-Item -Path (Join-Path $portableTemplateDir '*.txt') -Destination $OutputDir -Force
Copy-Item -Path (Join-Path $portableTemplateDir 'scripts\*') -Destination $scriptsOutDir -Force

Write-Host "[Build] Portable build complete: $OutputDir"
