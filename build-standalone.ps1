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
    $OutputDir = Join-Path $repoRoot "Files-Max-Standalone-$Platform"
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
    throw "vswhere.exe not found. Please install Visual Studio or VS Build Tools with C++ build tools."
}
$vsPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ([string]::IsNullOrWhiteSpace($vsPath)) {
    throw "Visual Studio with MSVC C++ tools not found."
}
Import-Module (Join-Path $vsPath 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll')
Enter-VsDevShell -VsInstallPath $vsPath -SkipAutomaticLocation -DevCmdArguments "-arch=$Platform -host_arch=x64" | Out-Null

# 2.5 Rebuild Files.App.Launcher.exe (C++) so standalone default file manager always ships the latest launcher
Write-Host "[Build] Building Files.App.Launcher.exe ($Configuration $Platform)..."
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

cl.exe /nologo /utf-8 /std:c++20 /O2 /MT /EHsc /W3 /DUNICODE /D_UNICODE /DNDEBUG /D_SILENCE_EXPERIMENTAL_COROUTINE_DEPRECATION_WARNINGS `
    /I"$wilInc" /I"$cppwinrtInc" /I"$(Join-Path $repoRoot 'src\Files.App.Launcher')" `
    "$(Join-Path $repoRoot 'src\Files.App.Launcher\FilesLauncher.cpp')" `
    "$(Join-Path $repoRoot 'src\Files.App.Launcher\OpenInFolder.cpp')" `
    /Fo"$launcherOutDir\\" /Fe"$launcherExe" `
    /link /SUBSYSTEM:WINDOWS /OPT:REF /OPT:ICF shell32.lib advapi32.lib ole32.lib oleaut32.lib propsys.lib user32.lib uuid.lib dwmapi.lib windowsapp.lib
if ($LASTEXITCODE -ne 0) { throw "Files.App.Launcher build failed ($LASTEXITCODE)" }

Copy-Item $launcherExe (Join-Path $repoRoot 'src\Files.App\Assets\FilesOpenDialog\Files.App.Launcher.exe') -Force

# 3. Publish standalone unpackaged NativeAOT EXE (WindowsAppSDKSelfContained=true)
Write-Host "[Build] Publishing standalone unpackaged Files.exe ($Configuration $Platform)..."
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$appProj = Join-Path $repoRoot 'src\Files.App\Files.App.csproj'
dotnet publish $appProj `
    -c $Configuration `
    -r "win-$Platform" `
    -p:Platform=$Platform `
    -p:UnpackagedBuild=true `
    -p:PublishProfile="win-$Platform" `
    -o $OutputDir `
    -m:$MaxCpuCount `
    -v:quiet `
    -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw "Standalone publish failed ($LASTEXITCODE)" }

$exePath = Join-Path $OutputDir 'Files.exe'
if (-not (Test-Path $exePath)) {
    throw "Expected standalone executable not found at $exePath"
}

$totalMB = [math]::Round(((Get-ChildItem $OutputDir -Recurse -File | Where-Object { $_.Extension -ne '.pdb' } | Measure-Object Length -Sum).Sum / 1MB), 1)
Write-Host ""
Write-Host "[Build] Standalone EXE build succeeded!" -ForegroundColor Green
Write-Host "  Output Dir : $OutputDir"
Write-Host "  Executable : $exePath"
Write-Host "  Data Dir   : %LOCALAPPDATA%\FilesMax"
Write-Host "  Payload    : ~${totalMB} MB (excluding optional .pdb symbols)"
