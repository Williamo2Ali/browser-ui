#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the Browser UI installer: Setup.exe in the project root.

.DESCRIPTION
    Full build pipeline (run it, then the installer is ready):
      1. Stops BrowserUI.exe if it is running (running files lock publishing).
      2. dotnet publish (Release, x64, framework-dependent) to installer\app.
      3. Copies BrowserUI.pri and *.xbf from the build output into
         installer\app, preserving folders (publish alone does not copy
         them; installer\BrowserUI.nsi expects them in the payload).
      4. Runs NSIS (makensis BrowserUI.nsi) from the installer folder.
         Output: <project root>\Setup.exe

    Prerequisites are NOT embedded in the installer. Install them manually
    on the target machine from prerequisites\ (in the numbered order).

.EXAMPLE
    .\Build-Setup.ps1
#>

[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$ProjectRoot  = $PSScriptRoot
$InstallerDir = Join-Path $ProjectRoot 'installer'
$StagingDir   = Join-Path $InstallerDir 'app'
$BuildDir     = Join-Path $ProjectRoot 'bin\x64\Release\net8.0-windows10.0.19041.0\win-x64'
$SetupName    = 'Setup.exe'

function Assert-NativeSuccess([string]$Step) {
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed (exit code $LASTEXITCODE)."
    }
}

# --- Preconditions -----------------------------------------------------------
if (-not (Test-Path (Join-Path $InstallerDir 'BrowserUI.nsi'))) {
    throw "BrowserUI.nsi not found in: $InstallerDir"
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet was not found in PATH.'
}

Push-Location $ProjectRoot
try {
    # --- 1. Stop the app if it is running ------------------------------------
    $running = Get-Process -Name 'BrowserUI' -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host 'BrowserUI is running - stopping it before publishing...'
        $running | Stop-Process -Force
        $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    }

    # --- 2. Publish -----------------------------------------------------------
    Write-Host 'Publishing (Release, x64, framework-dependent) to installer\app ...'
    & dotnet publish .\BrowserUI.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -o .\installer\app
    Assert-NativeSuccess 'dotnet publish'

    if (-not (Test-Path (Join-Path $StagingDir 'BrowserUI.exe'))) {
        throw "Publish output not found: $(Join-Path $StagingDir 'BrowserUI.exe')"
    }

    # --- 3. Copy PRI / XBF from the build output ------------------------------
    if (-not (Test-Path $BuildDir)) {
        throw "Build output not found: $BuildDir"
    }
    $script:CopiedCount = 0
    Get-ChildItem -LiteralPath $BuildDir -Recurse -File -Include '*.pri', '*.xbf' | ForEach-Object {
        $relative   = $_.FullName.Substring($BuildDir.Length + 1)
        $dest       = Join-Path $StagingDir $relative
        $destFolder = Split-Path $dest -Parent
        if (-not (Test-Path $destFolder)) {
            New-Item -ItemType Directory -Force -Path $destFolder | Out-Null
        }
        Copy-Item -LiteralPath $_.FullName -Destination $dest -Force
        $script:CopiedCount++
    }
    if ($script:CopiedCount -eq 0) {
        throw "No .pri/.xbf files were found under: $BuildDir"
    }
    Write-Host "Copied $($script:CopiedCount) PRI/XBF file(s) into installer\app."

    # --- 4. Build the installer with NSIS -------------------------------------
    $makensis = (Get-Command makensis -ErrorAction SilentlyContinue).Source
    if (-not $makensis) {
        foreach ($candidate in @('C:\Program Files (x86)\NSIS\makensis.exe',
                                 'C:\Program Files\NSIS\makensis.exe')) {
            if (Test-Path $candidate) { $makensis = $candidate; break }
        }
    }
    if (-not $makensis) {
        throw 'makensis.exe was not found. Install NSIS (https://nsis.sourceforge.io/) or add it to PATH.'
    }

    Write-Host 'Building installer with NSIS (makensis BrowserUI.nsi) ...'
    Push-Location $InstallerDir
    try {
        & $makensis 'BrowserUI.nsi'
        Assert-NativeSuccess 'makensis'
    }
    finally {
        Pop-Location
    }

    # BrowserUI.nsi writes ..\setup.exe - normalize the casing to Setup.exe.
    $setupFile = Get-ChildItem -LiteralPath $ProjectRoot -Filter 'setup.exe' -File |
                     Where-Object { $_.Name -ieq $SetupName } |
                     Select-Object -First 1
    if ($setupFile -and ($setupFile.Name -cne $SetupName)) {
        try {
            Rename-Item -LiteralPath $setupFile.FullName -NewName $SetupName -Force
            $setupFile = Get-Item (Join-Path $ProjectRoot $SetupName)
        }
        catch {
            Write-Warning "Could not rename to $SetupName (casing only); installer is: $($setupFile.FullName)"
        }
    }
    if (-not $setupFile) {
        throw "Installer was not created in the project root as $SetupName"
    }

    Write-Host ''
    Write-Host "Done. Installer: $($setupFile.FullName) ($([math]::Round($setupFile.Length / 1MB, 1)) MB)" -ForegroundColor Green
}
finally {
    Pop-Location
}
