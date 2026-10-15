# R11 instrument full re-run. Saves raw output to artifacts\r11-instruments-raw.txt
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File scripts\r11-instruments.ps1
# NOTE: keep this file ASCII-only (PS 5.1 misreads UTF-8 without BOM in comments).
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$sp = 'tools\OuLive.Spike\bin\Release\net10.0\OuLive.Spike.exe'
$out = 'artifacts\r11-instruments-raw.txt'
"" | Set-Content -Encoding UTF8 $out

function Run([string]$title, [string[]]$argv) {
    $o = & $argv[0] @($argv[1..($argv.Count - 1)]) 2>&1 | Out-String
    $ex = $LASTEXITCODE
    $block = "`n################ $title ################`nPS> & $($argv -join ' ')`n$o`nEXIT=$ex"
    Add-Content -Encoding UTF8 -Path $out -Value $block
}

# conversion (proper RIFF walk + WavReader)
Run 'A0 convert classic' @('dotnet', 'run', '--project', 'tools\OuLive.SynthSpike', '-c', 'Release', '--no-build', '--', '--convert-stereo', 'artifacts\r11-live-classic.wav', 'artifacts\r11-live-mono-classic.wav')
Run 'A0 convert new' @('dotnet', 'run', '--project', 'tools\OuLive.SynthSpike', '-c', 'Release', '--no-build', '--', '--convert-stereo', 'artifacts\r11-live-new.wav', 'artifacts\r11-live-mono-new.wav')

# A: periodicity / notes
foreach ($f in 'r11-live-mono-classic', 'r11-live-mono-new', 'r11-offline-classic', 'r11-offline-new') {
    Run "A --periodicity $f" @($sp, '--periodicity', "artifacts\$f.wav")
    Run "A --notes $f" @($sp, '--notes', "artifacts\$f.wav")
}

# steady-state slices (first-audible aligned + common steady segment)
Run 'ss slice live-classic' @($sp, '--slice', 'artifacts\r11-live-mono-classic.wav', '400', '1400', 'artifacts\r11-ss-live-classic.wav')
Run 'ss slice offline-classic' @($sp, '--slice', 'artifacts\r11-offline-classic.wav', '250', '1400', 'artifacts\r11-ss-offline-classic.wav')
Run 'ss slice live-new' @($sp, '--slice', 'artifacts\r11-live-mono-new.wav', '370', '1400', 'artifacts\r11-ss-live-new.wav')
Run 'ss slice offline-new' @($sp, '--slice', 'artifacts\r11-offline-new.wav', '250', '1400', 'artifacts\r11-ss-offline-new.wav')

# B: two-arm consistency
Run 'B full diff-envelope classic' @($sp, '--diff-envelope', 'artifacts\r11-live-mono-classic.wav', 'artifacts\r11-offline-classic.wav')
Run 'B full diff-envelope new' @($sp, '--diff-envelope', 'artifacts\r11-live-mono-new.wav', 'artifacts\r11-offline-new.wav')
Run 'B full spectra classic' @($sp, '--spectra', 'artifacts\r11-live-mono-classic.wav', 'artifacts\r11-offline-classic.wav')
Run 'B full spectra new' @($sp, '--spectra', 'artifacts\r11-live-mono-new.wav', 'artifacts\r11-offline-new.wav')
Run 'B ss diff-envelope classic' @($sp, '--diff-envelope', 'artifacts\r11-ss-live-classic.wav', 'artifacts\r11-ss-offline-classic.wav')
Run 'B ss diff-envelope new' @($sp, '--diff-envelope', 'artifacts\r11-ss-live-new.wav', 'artifacts\r11-ss-offline-new.wav')
Run 'B ss spectra classic' @($sp, '--spectra', 'artifacts\r11-ss-live-classic.wav', 'artifacts\r11-ss-offline-classic.wav')
Run 'B ss spectra new' @($sp, '--spectra', 'artifacts\r11-ss-live-new.wav', 'artifacts\r11-ss-offline-new.wav')
# ad-hoc pitch-matched reference (note 57)
Run 'B adhoc diff-envelope new(n57)' @($sp, '--diff-envelope', 'artifacts\r11-live-mono-new.wav', 'artifacts\r11-offline57-new.wav')
Run 'B adhoc diff-envelope classic(n57)' @($sp, '--diff-envelope', 'artifacts\r11-live-mono-classic.wav', 'artifacts\r11-offline57-classic.wav')
Run 'B adhoc spectra new(n57)' @($sp, '--spectra', 'artifacts\r11-live-mono-new.wav', 'artifacts\r11-offline57-new.wav')
Run 'B adhoc spectra classic(n57)' @($sp, '--spectra', 'artifacts\r11-live-mono-classic.wav', 'artifacts\r11-offline57-classic.wav')

# C: live cross-state (plus offline reference)
Run 'C live diff-envelope full' @($sp, '--diff-envelope', 'artifacts\r11-live-mono-classic.wav', 'artifacts\r11-live-mono-new.wav')
Run 'C live diff-envelope ss' @($sp, '--diff-envelope', 'artifacts\r11-ss-live-classic.wav', 'artifacts\r11-ss-live-new.wav')
Run 'C live spectra' @($sp, '--spectra', 'artifacts\r11-live-mono-classic.wav', 'artifacts\r11-live-mono-new.wav')
Run 'C offline spectra' @($sp, '--spectra', 'artifacts\r11-offline-classic.wav', 'artifacts\r11-offline-new.wav')

Write-Host "wrote $out"
