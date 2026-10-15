#!/usr/bin/env pwsh
# 跨语言端到端验证：
#   启动 C# 引擎进程 → C++ 探针（扮演插件）通过共享内存推 note_on →
#   引擎渲染 → C++ 侧读回音频并检查波形。
#
# 这一步验证的是**接口契约**（shared/include/ou_live_protocol.h），跨语言、跨进程。
param(
    [string]$Configuration = 'Release',
    [string]$Instance = 'xtest',
    [int]$Tone = 69,
    [int]$Frames = 24000,
    [int]$Block = 128,
    [int]$Chunk = 3,
    [string]$Voicebank = '',
    [switch]$Paced
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null

# 引擎按 UTF-8 写日志；PowerShell 5.1 默认按 GBK 读文件会乱码。
# 注意：Start-Process 的重定向会占住文件句柄，必须用 FileShare.ReadWrite 打开。
function Read-Utf8([string]$path) {
    if (-not (Test-Path $path)) { return '' }
    try {
        $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open,
                                     [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
        $sr = New-Object System.IO.StreamReader($fs, (New-Object System.Text.UTF8Encoding($false)))
        $text = $sr.ReadToEnd()
        $sr.Close()
        $fs.Close()
        return $text
    } catch {
        return ''
    }
}

$probe = Join-Path $artifacts 'ou_live_shm_probe.exe'
$engine = Join-Path $root "engine\OuLive.Engine\bin\$Configuration\net10.0\OuLive.Engine.exe"
$voicebank = if ($Voicebank -ne '') { $Voicebank } else { Join-Path $root 'testdata\synth-voicebank' }

# ---------- 1) 编译 C++ 探针 ----------
if (-not (Test-Path $probe)) {
    throw "找不到 $probe。请先编译 C++ 探针（见 docs/02-roadmap.md M1，或用 plugin/CMakeLists.txt）"
}

if (-not (Test-Path $engine)) {
    throw "找不到引擎可执行文件 $engine。请先跑 scripts/build.ps1"
}

# ---------- 2) 启动引擎 ----------
$shmName = "Local\OpenUtauLive.$Instance"
$stdout = Join-Path $artifacts 'engine.stdout.txt'
$stderr = Join-Path $artifacts 'engine.stderr.txt'
Remove-Item $stdout, $stderr -ErrorAction SilentlyContinue

Write-Host "==> 启动引擎（instance=$Instance, block=$Block, chunk=$Chunk）" -ForegroundColor Cyan
$proc = Start-Process -FilePath $engine `
    -ArgumentList @('--instance', $Instance, '--voicebank', $voicebank, '--block', $Block, '--chunk', $Chunk) `
    -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -NoNewWindow

try {
    $handshake = $null
    for ($i = 0; $i -lt 300; $i++) {
        Start-Sleep -Milliseconds 100
        $text = Read-Utf8 $stdout
        if ($text -match '"shmName"') { $handshake = ($text -split "`n")[0]; break }
    }
    if (-not $handshake) {
        Write-Host "引擎未在 30 s 内握手，stderr：" -ForegroundColor Red
        Write-Host (Read-Utf8 $stderr)
        throw '握手失败'
    }
    Write-Host "    握手: $handshake" -ForegroundColor DarkGray

    # 等音源预热完成（引擎在 stderr 打印"音源 ... 预热"）
    for ($i = 0; $i -lt 300; $i++) {
        if ((Read-Utf8 $stderr) -match '—— 已就绪') { break }   # 音源行，别匹配到控制面的'已就绪'
        Start-Sleep -Milliseconds 100
    }

    $probeArgs = @('--name', $shmName, '--play-note', $Tone, '--frames', $Frames, '--block', $Block)
    if ($Paced) { $probeArgs += '--paced' }
    Write-Host ("==> C++ 探针演奏一个音（tone={0}, {1} 帧, 块 {2}{3}）" -f $Tone, $Frames, $Block,
        $(if ($Paced) { "，实时节拍" } else { "，等引擎供数" })) -ForegroundColor Cyan
    & $probe @probeArgs
    $probeExit = $LASTEXITCODE

    Write-Host ""
    Write-Host "==> 引擎侧日志" -ForegroundColor Cyan
    (Read-Utf8 $stderr) -split "`r?`n" | Where-Object { $_ -ne '' } | Select-Object -Last 8 |
        ForEach-Object { Write-Host "    $_" -ForegroundColor DarkGray }

    if ($probeExit -ne 0) { throw "跨语言验证未通过（探针退出码 $probeExit）" }
    Write-Host ""
    Write-Host "跨语言端到端验证通过：C++ 插件侧 ↔ 共享内存 ↔ C# 引擎" -ForegroundColor Green
}
finally {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    }
    Get-Process -Name 'OuLive.Engine' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}
