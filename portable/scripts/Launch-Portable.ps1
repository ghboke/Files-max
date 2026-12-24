param(
    [switch]$RegisterOnly,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$PassThruArgs
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Core') {
    Import-Module Appx -UseWindowsPowerShell -WarningAction SilentlyContinue
}

$portableRoot = Split-Path -Parent $PSScriptRoot
$appDir = Join-Path $portableRoot 'app'
$manifestPath = Join-Path $appDir 'AppxManifest.xml'
$depDir = Join-Path $portableRoot 'Dependencies'

if (-not (Test-Path $manifestPath)) {
    throw "AppxManifest.xml not found at: $manifestPath"
}

[xml]$manifest = Get-Content -Path $manifestPath -Raw
$pkgName = $manifest.Package.Identity.Name
$pkgVersion = [Version]$manifest.Package.Identity.Version

# Read execution alias from AppxManifest dynamically (e.g. files-max.exe)
$nsmgr = New-Object System.Xml.XmlNamespaceManager($manifest.NameTable)
$nsmgr.AddNamespace('pkg', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
$nsmgr.AddNamespace('uap5', 'http://schemas.microsoft.com/appx/manifest/uap/windows10/5')
$aliasNode = $manifest.SelectSingleNode('//uap5:ExecutionAlias', $nsmgr)
$aliasName = if ($aliasNode -and $aliasNode.Alias) { $aliasNode.Alias } else { 'files-max.exe' }

function Ensure-WindowsAppRuntime {
    $deps = $manifest.Package.Dependencies.PackageDependency
    foreach ($dep in $deps) {
        $depName = $dep.Name
        $minVer = [Version]$dep.MinVersion
        $installed = Get-AppxPackage -Name $depName -ErrorAction SilentlyContinue |
            Where-Object { [Version]$_.Version -ge $minVer }
        if (-not $installed) {
            Write-Host "[Files Max Portable] Installing runtime dependency: $depName (>= $minVer)..."
            $msixFiles = Get-ChildItem -Path $depDir -Filter '*.msix' -ErrorAction SilentlyContinue
            foreach ($file in $msixFiles) {
                Add-AppxPackage -Path $file.FullName -ErrorAction Stop
            }
        }
    }
}

$existing = Get-AppxPackage -Name $pkgName -ErrorAction SilentlyContinue
$needsRegister = $true

if ($existing) {
    $existingPath = $existing.InstallLocation.TrimEnd('\')
    $targetPath = $appDir.TrimEnd('\')
    if ($existingPath.Equals($targetPath, [System.StringComparison]::OrdinalIgnoreCase) -and ([Version]$existing.Version -eq $pkgVersion)) {
        $needsRegister = $false
    } else {
        Write-Host "[Files Max Portable] Folder moved or version changed. Updating registration..."
        Get-Process -Name 'Files', 'Files.App.Server' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -and $_.Path.StartsWith($existingPath, [System.StringComparison]::OrdinalIgnoreCase) } |
            Stop-Process -Force -ErrorAction SilentlyContinue
        foreach ($pkg in $existing) {
            Remove-AppxPackage -Package $pkg.PackageFullName -ErrorAction Stop
        }
    }
}

if ($needsRegister) {
    Ensure-WindowsAppRuntime
    Write-Host "[Files Max Portable] Registering in-place from: $appDir"
    try {
        Add-AppxPackage -Register $manifestPath -ErrorAction Stop
    } catch {
        Write-Host ""
        Write-Host "[ERROR] Registration failed. Make sure Windows Developer Mode is enabled:" -ForegroundColor Red
        Write-Host "        Settings -> System -> For developers -> Developer Mode (ON)" -ForegroundColor Yellow
        throw
    }
    $existing = Get-AppxPackage -Name $pkgName -ErrorAction Stop
}

if ($RegisterOnly) {
    Write-Host "[Files Max Portable] Registered successfully: $($existing.PackageFullName)"
    exit 0
}

$appId = "shell:AppsFolder\$($existing.PackageFamilyName)!App"
if ($PassThruArgs -and $PassThruArgs.Count -gt 0) {
    $alias = Join-Path $env:LOCALAPPDATA "Microsoft\WindowsApps\$aliasName"
    if (Test-Path $alias) {
        Start-Process -FilePath $alias -ArgumentList $PassThruArgs
        exit 0
    }
}

Start-Process -FilePath 'explorer.exe' -ArgumentList $appId
