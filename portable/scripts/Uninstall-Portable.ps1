$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Core') {
    Import-Module Appx -UseWindowsPowerShell -WarningAction SilentlyContinue
}

$portableRoot = Split-Path -Parent $PSScriptRoot
$manifestPath = Join-Path $portableRoot 'app\AppxManifest.xml'

$pkgName = 'FilesMax'
if (Test-Path $manifestPath) {
    [xml]$manifest = Get-Content -Path $manifestPath -Raw
    $pkgName = $manifest.Package.Identity.Name
}

$pkgs = Get-AppxPackage -Name $pkgName -ErrorAction SilentlyContinue
if (-not $pkgs) {
    Write-Host "[Files Max Portable] Package '$pkgName' is not currently registered."
    exit 0
}

Write-Host "[Files Max Portable] Stopping running $pkgName processes..."
foreach ($pkg in $pkgs) {
    $installLoc = $pkg.InstallLocation
    if ($installLoc) {
        Get-Process -Name 'Files', 'Files.App.Server' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path.StartsWith($installLoc, [System.StringComparison]::OrdinalIgnoreCase) } |
            Stop-Process -Force -ErrorAction SilentlyContinue
    }
    Write-Host "[Files Max Portable] Unregistering: $($pkg.PackageFullName)"
    Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop
}

Write-Host "[Files Max Portable] Done! You can now safely move or delete this folder."
