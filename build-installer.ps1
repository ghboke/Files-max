param(
    [string]$Version = '1.0.0',
    [string]$Platform = 'x64',
    [string]$DotnetDir = '',
    [int]$MaxCpuCount = 8,
    [switch]$SkipBuild,
    [switch]$NoSign,
    [string]$CertThumbprint = '',
    [string]$SignConfigPath = ''
)

$ErrorActionPreference = 'Stop'
[System.Diagnostics.Process]::GetCurrentProcess().PriorityClass = 'BelowNormal'

$repoRoot = $PSScriptRoot
$stagingDir = Join-Path $repoRoot "Files-Max-Standalone-$Platform"
$releaseDir = Join-Path $repoRoot 'release'
$installerDir = Join-Path $repoRoot 'installer'
$nsiScript = Join-Path $installerDir 'FilesMax.nsi'
$generatedUninstall = Join-Path $installerDir 'generated-uninstall.nsh'
$localSignConfig = Join-Path $installerDir 'sign.local.json'
$iconFile = Join-Path $repoRoot 'src\Files.App\Assets\AppTiles\Release\Logo.ico'

$setupExe = Join-Path $releaseDir "Files-Max-$Version-$Platform-Setup.exe"
$portable7z = Join-Path $releaseDir "Files-Max-$Version-$Platform-Portable.7z"

if (-not (Test-Path $iconFile)) {
    throw "Release icon not found at $iconFile"
}

$makensis = (Get-Command makensis -ErrorAction SilentlyContinue)?.Source
if (-not $makensis) {
    throw 'makensis.exe not found on PATH. Please install NSIS.'
}

$sevenZip = (Get-Command 7z -ErrorAction SilentlyContinue)?.Source
if (-not $sevenZip) {
    throw '7z.exe not found on PATH. Please install 7-Zip.'
}

function Resolve-SigningCertificate {
    $thumb = $CertThumbprint
    if ([string]::IsNullOrWhiteSpace($thumb)) {
        $thumb = $env:FILES_MAX_CERT_THUMBPRINT
    }

    $cfgCandidate = $SignConfigPath
    if ([string]::IsNullOrWhiteSpace($cfgCandidate)) {
        $cfgCandidate = $env:FILES_MAX_SIGN_CONFIG
    }
    if ([string]::IsNullOrWhiteSpace($cfgCandidate) -and (Test-Path -LiteralPath $localSignConfig)) {
        $cfgCandidate = $localSignConfig
    }

    if ([string]::IsNullOrWhiteSpace($thumb) -and -not [string]::IsNullOrWhiteSpace($cfgCandidate) -and (Test-Path -LiteralPath $cfgCandidate)) {
        try {
            $cfg = Get-Content -LiteralPath $cfgCandidate -Raw | ConvertFrom-Json
            if ($cfg.thumbprint) {
                $thumb = [string]$cfg.thumbprint
            }
            elseif ($cfg.certConfigPath -and (Test-Path -LiteralPath $cfg.certConfigPath)) {
                $nested = Get-Content -LiteralPath $cfg.certConfigPath -Raw | ConvertFrom-Json
                if ($nested.thumbprint) {
                    $thumb = [string]$nested.thumbprint
                }
            }
        }
        catch {
            Write-Host "WARNING: Failed to read sign config '$cfgCandidate': $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }

    if ([string]::IsNullOrWhiteSpace($thumb)) {
        return $null
    }

    $cert = Get-Item "Cert:\CurrentUser\My\$thumb" -ErrorAction SilentlyContinue
    if ($cert -and $cert.HasPrivateKey) {
        return $cert
    }
    return $null
}

function Invoke-CodeSign {
    param(
        [string[]]$FilePaths,
        [System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
        [switch]$PreserveValidThirdParty
    )

    $targets = @($FilePaths | Where-Object { $_ -and (Test-Path -LiteralPath $_) })
    if ($targets.Count -eq 0) {
        return
    }

    $tsServers = @(
        'http://timestamp.digicert.com',
        'http://timestamp.sectigo.com',
        'http://time.certum.pl'
    )

    $signedNow = 0
    $skippedValid = 0
    $noTsCount = 0

    foreach ($p in $targets) {
        $leaf = Split-Path -Leaf $p
        if ($PreserveValidThirdParty) {
            $before = Get-AuthenticodeSignature -FilePath $p
            if ($before.Status -eq 'Valid' -and $before.SignerCertificate -and $before.SignerCertificate.Thumbprint -ne $Certificate.Thumbprint) {
                $skippedValid++
                continue
            }
        }

        $sig = $null
        for ($i = 0; $i -lt 6 -and -not ($sig -and $sig.Status -eq 'Valid' -and $sig.TimeStamperCertificate); $i++) {
            $ts = $tsServers[$i % $tsServers.Count]
            $null = Set-AuthenticodeSignature -FilePath $p -Certificate $Certificate -HashAlgorithm SHA256 -TimestampServer $ts -ErrorAction SilentlyContinue
            $sig = Get-AuthenticodeSignature -FilePath $p
        }

        if (-not ($sig -and $sig.Status -eq 'Valid')) {
            $null = Set-AuthenticodeSignature -FilePath $p -Certificate $Certificate -HashAlgorithm SHA256 -ErrorAction SilentlyContinue
            $sig = Get-AuthenticodeSignature -FilePath $p
        }

        if (-not ($sig -and $sig.SignerCertificate)) {
            throw "Code signing failed for $p (status=$($sig.Status))"
        }
        if ($sig.Status -ne 'Valid') {
            throw "Code signature is not Valid for $p (status=$($sig.Status), message=$($sig.StatusMessage))"
        }

        $signedNow++
        $hasTs = $null -ne $sig.TimeStamperCertificate
        if (-not $hasTs) {
            $noTsCount++
        }
        Write-Host ("  + $leaf" + $(if ($hasTs) { "  [SHA256 + Timestamp]" } else { "  [SHA256, NO TIMESTAMP]" })) -ForegroundColor DarkGray
    }

    if ($noTsCount -gt 0) {
        Write-Host "[Sign] Signed $signedNow file(s) ($skippedValid third-party valid kept), WARNING: $noTsCount without timestamp." -ForegroundColor Yellow
    }
    else {
        Write-Host "[Sign] Signed $signedNow file(s) with SHA256 + RFC3161 timestamp ($skippedValid third-party valid kept)." -ForegroundColor Green
    }
}

# Stop stale compiler processes so build outputs are not locked
Get-Process -Name 'Microsoft.UI.Xaml.Markup.Compiler' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

# 1. Build Release NativeAOT standalone payload
if (-not $SkipBuild) {
    $buildScript = Join-Path $repoRoot 'build-standalone.ps1'
    $buildArgs = @{
        Configuration = 'Release'
        Platform      = $Platform
        OutputDir     = $stagingDir
        MaxCpuCount   = $MaxCpuCount
    }
    if (-not [string]::IsNullOrWhiteSpace($DotnetDir)) {
        $buildArgs.DotnetDir = $DotnetDir
    }
    & $buildScript @buildArgs
}

$exePath = Join-Path $stagingDir 'Files.exe'
if (-not (Test-Path $exePath)) {
    throw "Published Files.exe not found at $exePath"
}

# Remove optional .pdb files from staging (single-file deletion only)
Get-ChildItem -Path $stagingDir -Recurse -File -Filter '*.pdb' | ForEach-Object {
    Remove-Item -LiteralPath $_.FullName -Force
}

# 2. Authenticode-sign unsigned payload PE files (.exe / .dll) before packaging
$signCert = $null
if ($NoSign) {
    Write-Host "[Sign] Skipping code signing (-NoSign)." -ForegroundColor Yellow
}
else {
    $signCert = Resolve-SigningCertificate
    if ($signCert) {
        Write-Host ""
        Write-Host "[Sign] Signing payload PE files with $($signCert.Subject) ..." -ForegroundColor Cyan
        $peFiles = Get-ChildItem -Path $stagingDir -Recurse -File | Where-Object { $_.Extension -in '.exe', '.dll' } | Sort-Object FullName
        Invoke-CodeSign -FilePaths ($peFiles | ForEach-Object { $_.FullName }) -Certificate $signCert -PreserveValidThirdParty

        # Verify every PE in staging now carries a Valid signature
        $invalidPes = @()
        foreach ($pe in $peFiles) {
            $check = Get-AuthenticodeSignature -FilePath $pe.FullName
            if ($check.Status -ne 'Valid') {
                $invalidPes += "$([IO.Path]::GetRelativePath($stagingDir, $pe.FullName)) ($($check.Status))"
            }
        }
        if ($invalidPes.Count -gt 0) {
            throw ("Unsigned or invalid PE files remain in staging:`n  " + ($invalidPes -join "`n  "))
        }
        Write-Host "[Sign] Verified all $($peFiles.Count) payload PE files have Valid Authenticode signatures." -ForegroundColor Green
    }
    else {
        Write-Host "[Sign] WARNING: No local code-signing certificate configured; continuing unsigned (pass -NoSign to silence)." -ForegroundColor Yellow
    }
}

New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

# 3. Generate exact NSIS uninstall file list (safe: never uses blind RMDir /r on $INSTDIR)
$files = Get-ChildItem -Path $stagingDir -Recurse -File | Sort-Object FullName
$dirs = Get-ChildItem -Path $stagingDir -Recurse -Directory | Sort-Object { $_.FullName.Length } -Descending

$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add('; Auto-generated by build-installer.ps1 - do not edit manually')
foreach ($f in $files) {
    $rel = $f.FullName.Substring($stagingDir.Length).TrimStart('\')
    $lines.Add("Delete `"`$INSTDIR\$rel`"")
}
foreach ($d in $dirs) {
    $rel = $d.FullName.Substring($stagingDir.Length).TrimStart('\')
    $lines.Add("RMDir `"`$INSTDIR\$rel`"")
}
# Write UTF-8 with BOM + CRLF for NSIS Unicode compiler
[System.IO.File]::WriteAllText($generatedUninstall, ($lines -join "`r`n") + "`r`n", [System.Text.UTF8Encoding]::new($true))

# 4. Compile NSIS Chinese Installer
Write-Host ""
Write-Host "[Package] Building NSIS installer: $setupExe ..." -ForegroundColor Cyan
if (Test-Path $setupExe) {
    Remove-Item -LiteralPath $setupExe -Force
}

$viVersion = if ($Version -match '^\d+\.\d+\.\d+$') { "$Version.0" } else { $Version }
& $makensis `
    "/INPUTCHARSET" "UTF8" `
    "/DAPP_VERSION=$Version" `
    "/DAPP_VI_VERSION=$viVersion" `
    "/DSOURCE_DIR=$stagingDir" `
    "/DOUTPUT_FILE=$setupExe" `
    "/DICON_FILE=$iconFile" `
    $nsiScript
if ($LASTEXITCODE -ne 0) {
    throw "makensis failed with exit code $LASTEXITCODE"
}

if ($signCert) {
    Write-Host ""
    Write-Host "[Sign] Signing NSIS installer: $(Split-Path -Leaf $setupExe) ..." -ForegroundColor Cyan
    Invoke-CodeSign -FilePaths @($setupExe) -Certificate $signCert
}

# 5. Build 7z Portable archive (from already-signed staging payload)
Write-Host ""
Write-Host "[Package] Building 7z portable archive: $portable7z ..." -ForegroundColor Cyan
if (Test-Path $portable7z) {
    Remove-Item -LiteralPath $portable7z -Force
}

Push-Location $stagingDir
try {
    & $sevenZip a -t7z -mx=9 -m0=lzma2 "-mmt=$MaxCpuCount" $portable7z '*' | Select-Object -Last 10
    if ($LASTEXITCODE -ne 0) {
        throw "7z failed with exit code $LASTEXITCODE"
    }
}
finally {
    Pop-Location
}

# 6. Summary & SHA256
Write-Host ""
Write-Host "[Package] Release packaging completed!" -ForegroundColor Green
foreach ($artifact in @($setupExe, $portable7z)) {
    $item = Get-Item $artifact
    $mb = [math]::Round($item.Length / 1MB, 2)
    $sha = (Get-FileHash -Path $artifact -Algorithm SHA256).Hash
    Write-Host "  $($item.Name)  ($mb MB)"
    Write-Host "    Path  : $($item.FullName)"
    Write-Host "    SHA256: $sha"
}
