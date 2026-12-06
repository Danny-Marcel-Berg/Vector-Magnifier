<#
.SYNOPSIS
    Erstellt ein vollstaendig portables ZoomHost + NVDA-Paket fuer einen USB-Stick (oder beliebigen Ordner).
.PARAMETER TargetDir
    Zielordner (Standard: ZoomHost\bin\x64\Release-Updated im Repo, oder z. B. "F:\ZoomHost").
.PARAMETER NvdaSourceDir
    Quellordner einer vorhandenen NVDA-Installation (Standard: C:\Program Files\NVDA).
.PARAMETER SkipUserConfig
    Kopiert keine lokalen NVDA-Benutzereinstellungen (%AppData%\nvda) in NVDA\userConfig.
#>
[CmdletBinding()]
param(
    [string]$TargetDir = '',
    [string]$NvdaSourceDir = '',
    [switch]$SkipUserConfig
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projPath = Join-Path $repoRoot 'ZoomHost\ZoomHost.csproj'
if ([string]::IsNullOrWhiteSpace($TargetDir)) {
    $TargetDir = Join-Path $repoRoot 'ZoomHost\bin\x64\Release-Updated'
}

if ([string]::IsNullOrWhiteSpace($NvdaSourceDir)) {
    foreach ($candidate in @(
        (Join-Path $env:ProgramFiles 'NVDA'),
        (Join-Path ${env:ProgramFiles(x86)} 'NVDA'),
        (Join-Path $env:LOCALAPPDATA 'NVDA')
    )) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path (Join-Path $candidate 'nvda.exe'))) {
            $NvdaSourceDir = $candidate
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($NvdaSourceDir) -or -not (Test-Path (Join-Path $NvdaSourceDir 'nvda.exe'))) {
    throw 'Keine NVDA-Installation gefunden. Bitte -NvdaSourceDir angeben.'
}

$dotnetExe = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnetExe)) {
    $dotnetExe = 'dotnet'
}

$procs = Get-Process ZoomHost -ErrorAction SilentlyContinue
if ($procs) {
    Write-Host 'Beende laufende ZoomHost-Instanzen...' -ForegroundColor Cyan
    foreach ($p in $procs) { $p.CloseMainWindow() | Out-Null }
    Start-Sleep -Milliseconds 1200
    Get-Process ZoomHost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

Write-Host "1/4 Baue & veroeffentliche ZoomHost (Release | win-x64) nach '$TargetDir'..." -ForegroundColor Cyan
& $dotnetExe publish $projPath -c Release -r win-x64 --self-contained true -p:Platform=x64 -o $TargetDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish fehlgeschlagen (ExitCode $LASTEXITCODE)."
}

$nvdaTargetDir = Join-Path $TargetDir 'NVDA'
Write-Host "2/4 Kopiere NVDA als portable USB-Variante nach '$nvdaTargetDir'..." -ForegroundColor Cyan
if (Test-Path $nvdaTargetDir) {
    Remove-Item $nvdaTargetDir -Recurse -Force
}
New-Item -ItemType Directory -Path $nvdaTargetDir -Force | Out-Null

# Robocopy kopiert schnell und sauber ohne das System-Uninstall/UIAccess-Zeug
$null = robocopy $NvdaSourceDir $nvdaTargetDir /E /XF 'uninstall.exe' 'nvda_uiAccess.exe' /R:2 /W:1
if ($LASTEXITCODE -ge 8) {
    throw "robocopy fuer NVDA fehlgeschlagen (ExitCode $LASTEXITCODE)."
}

# Auf USB-Sticks ohne Program Files/Signatur muss nvda.exe die Non-UIAccess-Variante sein
$noUiAccess = Join-Path $nvdaTargetDir 'nvda_noUIAccess.exe'
$portableNvdaExe = Join-Path $nvdaTargetDir 'nvda.exe'
if (Test-Path $noUiAccess) {
    Copy-Item -Path $noUiAccess -Destination $portableNvdaExe -Force
}

$userConfigDir = Join-Path $nvdaTargetDir 'userConfig'
New-Item -ItemType Directory -Path $userConfigDir -Force | Out-Null
$roamingNvdaConfig = Join-Path $env:APPDATA 'nvda'
if (-not $SkipUserConfig -and (Test-Path $roamingNvdaConfig)) {
    Write-Host '3/4 Uebernehme lokale NVDA-Konfiguration nach NVDA\userConfig...' -ForegroundColor Cyan
    $null = robocopy $roamingNvdaConfig $userConfigDir /E /XD 'updates' /XF 'updateCheckState.pickle' '*.log' /R:2 /W:1
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy fuer userConfig fehlgeschlagen (ExitCode $LASTEXITCODE)."
    }
} else {
    Write-Host '3/4 Leeren NVDA\userConfig-Ordner vorbereitet.' -ForegroundColor Cyan
}

Write-Host '4/4 Aktiviere portablen Einstellungsmodus (portable.txt + settings.json)...' -ForegroundColor Cyan
$portableMarker = Join-Path $TargetDir 'portable.txt'
Set-Content -Path $portableMarker -Value 'Portable ZoomHost + NVDA bundle' -Encoding UTF8

$targetSettings = Join-Path $TargetDir 'settings.json'
$roamingSettings = Join-Path $env:APPDATA 'ZoomHost\settings.json'
if (-not (Test-Path $targetSettings) -and (Test-Path $roamingSettings)) {
    Copy-Item -Path $roamingSettings -Destination $targetSettings -Force
}

Write-Host ''
Write-Host 'Portables ZoomHost + NVDA Paket ist fertig:' -ForegroundColor Green
Write-Host "  Zielordner : $TargetDir" -ForegroundColor White
Write-Host "  ZoomHost   : $(Join-Path $TargetDir 'ZoomHost.exe')" -ForegroundColor White
Write-Host "  NVDA       : $portableNvdaExe" -ForegroundColor White
Write-Host '  Den gesamten Zielordner einfach auf den USB-Stick kopieren.' -ForegroundColor Gray
