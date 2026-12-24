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
