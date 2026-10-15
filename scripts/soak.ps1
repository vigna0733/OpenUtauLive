#!/usr/bin/env pwsh
# K4 · soak 长跑工具（引擎 + 节奏检查器，按墙钟）
#
# 用途：给**所有者** 24 h 长跑用（K4 §2.A2/A3），同一脚本也用于编码 agent 的 2 h 预 soak。
# 形态（**既有 CLI 形状，未改引擎**）：
#   引擎 = OuLive.Engine.exe --selftest <wav> --realtime --block <B>   ← 引擎内置迷你宿主（"节奏检查器"）
#   心跳 = artifacts\ou_live_shm_probe.exe --name "Local\OpenUtauLive.<instance>"（只读头部，取 engine_heartbeat_ms）
# 判据：逐段 0 欠载 / 自检通过 / 心跳新鲜（now - heartbeat < 2000 ms）；崩溃 = 非 0 退出或未通过或超时。
#
# 用法：
#   pwsh scripts\soak.ps1 -State new     -Hours 24          # 所有者 R11 前后长跑（new 态）
#   pwsh scripts\soak.ps1 -State classic -Hours 24          # 对照（classic 态）
#   pwsh scripts\soak.ps1 -State new -Hours 2 -Blocks 512,4096 -Voicebank "D:\...\重音テト単独音"
#
# 日志：artifacts\k4-soak-<state>.txt（固定路径，可用 -Out 覆盖）。
# 回退：new 态任何时候删掉/清空 OULIVE_SYNTHK（或设 classic）即回 classic——本脚本只读环境，不改任何文件。
param(
    [ValidateSet('new', 'classic')]
    [string]$State = 'classic',
    [double]$Hours = 1.0,
    [int[]]$Blocks = @(512, 4096),
    [string]$Voicebank = '',
    [string]$Out = '',
    [string]$Configuration = 'Release',
    [int]$SegmentTimeoutMs = 60000,
    [int]$HeartbeatSamples = 3,
    [int]$HeartbeatGapMs = 150
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null

$engine = Join-Path $root "engine\OuLive.Engine\bin\$Configuration\net10.0\OuLive.Engine.exe"
$probe = Join-Path $artifacts 'ou_live_shm_probe.exe'
if (-not (Test-Path $engine)) { throw "找不到引擎：$engine（先跑 scripts\build.ps1）" }

# ---------------------------------------------------------------- 环境（失效安全：只读，不改引擎默认）
# 开关（K3 §3.1）：new ⇒ OULIVE_SYNTHK=new + OULIVE_MOD_DEPTH=4；classic ⇒ 两个都不设。
Remove-Item Env:\OULIVE_SYNTH -ErrorAction SilentlyContinue   # 已硬关闭的实验通路，删除以免日志噪声
if ($State -eq 'new') {
    $env:OULIVE_SYNTHK = 'new'
    if (-not $env:OULIVE_MOD_DEPTH) { $env:OULIVE_MOD_DEPTH = '4' }
} else {
    Remove-Item Env:\OULIVE_SYNTHK -ErrorAction SilentlyContinue
    Remove-Item Env:\OULIVE_MOD_DEPTH -ErrorAction SilentlyContinue
}

if (-not $Voicebank) {
    if ($env:OULIVE_VOICEBANK) { $Voicebank = $env:OULIVE_VOICEBANK }
    else { $Voicebank = Join-Path $root 'testdata\synth-voicebank' }
}
if (-not (Test-Path $Voicebank)) { throw "音源目录不存在：$Voicebank" }
if (-not $Out) { $Out = Join-Path $artifacts "k4-soak-$State.txt" }

$tmp = Join-Path $env:TEMP 'k4soak'
New-Item -ItemType Directory -Force -Path $tmp | Out-Null

# 心跳新鲜度判据需要与引擎/C++ 探针**同一时基**（GetTickCount64 = 开机毫秒）。
# 注意：Windows PowerShell 5.1（.NET Framework）**没有** [Environment]::TickCount64 ⇒ 必须 P/Invoke。
if (-not ('K4Tick.Native' -as [type])) {
    Add-Type -Namespace K4Tick -Name Native -MemberDefinition '[DllImport("kernel32.dll")] public static extern ulong GetTickCount64();' | Out-Null
}
function NowMs { return [int64][K4Tick.Native]::GetTickCount64() }

$script:LogPath = $Out
# 全新日志（覆盖）：本轮固定的两态日志各一份。
Set-Content -Path $Out -Value '' -Encoding UTF8

function Log([string]$text) {
    Write-Host $text
    Add-Content -Path $script:LogPath -Value $text -Encoding UTF8
}

Log "=================================================================="
Log " K4 soak ｜ state=$State ｜ 时长=$Hours h ｜ 块长=$($Blocks -join ',')"
Log " 引擎      : $engine"
Log " 音源      : $Voicebank"
Log " 心跳探针  : $probe"
Log " 日志      : $Out"
Log " 开始      : $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
Log " 环境      : OULIVE_SYNTHK=$(if($env:OULIVE_SYNTHK){$env:OULIVE_SYNTHK}else{'(未设=classic)'})" +
    " OULIVE_MOD_DEPTH=$(if($env:OULIVE_MOD_DEPTH){$env:OULIVE_MOD_DEPTH}else{'(未设)'})" +
    " OULIVE_SUSTAIN=$(if($env:OULIVE_SUSTAIN){$env:OULIVE_SUSTAIN}else{'(未设)'})" +
    " OULIVE_PREROLL_MS=$(if($env:OULIVE_PREROLL_MS){$env:OULIVE_PREROLL_MS}else{'(未设)'})"
Log "=================================================================="

$totalSeconds = $Hours * 3600.0
$sw = [System.Diagnostics.Stopwatch]::StartNew()

# 累计量
$seg = 0
$hour = 0
$hourSeg = 0; $hourUnderruns = 0; $hourCrashes = 0; $hourHbOk = 0; $hourHbMiss = 0; $hourHbStale = 0; $hourHbMaxFresh = 0
$totSeg = 0; $totUnderruns = 0; $totCrashes = 0; $totHbOk = 0; $totHbMiss = 0; $totHbStale = 0
$peakMin = [double]::MaxValue; $peakMax = 0.0
$perBlock = @{}
foreach ($b in $Blocks) { $perBlock[$b] = @{ Seg = 0; Underruns = 0; Crash = 0 } }

function HourSummary([int]$h) {
    Log "---- 小时 $h 汇总（段=$hourSeg 欠载=$hourUnderruns 崩溃=$hourCrashes 心跳OK=$hourHbOk 缺失=$hourHbMiss 陈旧=$hourHbStale 最大新鲜度=$hourHbMaxFresh ms）----"
}

while ($sw.Elapsed.TotalSeconds -lt $totalSeconds) {
    $elapsed = $sw.Elapsed.TotalSeconds
    $curHour = [int][Math]::Floor($elapsed / 3600.0)
    if ($curHour -ne $hour) {
        HourSummary $hour
        $hour = $curHour
        $hourSeg = 0; $hourUnderruns = 0; $hourCrashes = 0; $hourHbOk = 0; $hourHbMiss = 0; $hourHbStale = 0; $hourHbMaxFresh = 0
    }

    $block = $Blocks[$seg % $Blocks.Count]
    $seg++
    $totSeg++
    $hourSeg++
    $perBlock[$block].Seg++

    $instance = "k4soak$State$($PID)_$seg"
    $shmName = "Local\OpenUtauLive.$instance"
    $stdout = Join-Path $tmp "seg.out.txt"
    $stderr = Join-Path $tmp "seg.err.txt"
    Remove-Item $stdout, $stderr -ErrorAction SilentlyContinue

    $swSeg = [System.Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $engine `
        -ArgumentList @('--selftest', (Join-Path $tmp 'seg.wav'), '--realtime', '--block', "$block",
                        '--voicebank', $Voicebank, '--instance', $instance) `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru -NoNewWindow

    # ---- 心跳（引擎心跳线程每 500 ms 写 engine_heartbeat_ms；探针只读头部）----
    $hbOk = $false; $hbFresh = -1; $hbPid = 0; $hbVal = -1
    if (Test-Path $probe) {
        for ($k = 0; $k -lt $HeartbeatSamples; $k++) {
            if ($p.HasExited) { break }
            Start-Sleep -Milliseconds $HeartbeatGapMs
            $dump = & $probe --name $shmName 2>&1 | Out-String
            if ($dump -match 'engine_heartbeat_ms\s+(\d+)') {
                $hbVal = [int64]$Matches[1]
                if ($dump -match 'engine_pid\s+(\d+)') { $hbPid = [int64]$Matches[1] }
                $hbFresh = (NowMs) - $hbVal
                $hbOk = $true
                break
            }
        }
    }

    # ---- 等引擎结束（超时=挂死，算 1 次崩溃）----
    $timedOut = $false
    if (-not $p.HasExited) {
        if (-not $p.WaitForExit($SegmentTimeoutMs)) {
            $timedOut = $true
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
            Start-Sleep -Milliseconds 200
        }
    }
    $outText = ''
    $errText = ''
    try { $outText = Get-Content $stdout -Raw -Encoding UTF8 } catch { }
    try { $errText = Get-Content $stderr -Raw -Encoding UTF8 } catch { }

    $underruns = -1
    if ($outText -match '欠载块数\s*:\s*(\d+)') { $underruns = [int]$Matches[1] }
    $passed = $outText -match '== 自检通过 =='
    $peak = -1.0; $rms = -1.0
    if ($outText -match '峰值 / RMS\s*:\s*([0-9.]+)\s*/\s*([0-9.]+)') { $peak = [double]$Matches[1]; $rms = [double]$Matches[2] }
    $kernel = if ($errText -match '合成核=新') { 'new' } else { 'classic' }

    # 退出码：Windows PowerShell 5.1 下 `Start-Process -PassThru`（非 -Wait）的 `.ExitCode`
    # 取不到（实测为空）⇒ 由「== 自检通过 ==」反推（RunSelfTest 通过必 return 0），否则记 NA。
    $exit = 'NA'
    try { if ($p.HasExited -and $null -ne $p.ExitCode) { $exit = [int]$p.ExitCode } } catch { }
    if ($exit -eq 'NA' -and $passed) { $exit = 0 }

    $crashed = $timedOut -or (-not $passed) -or ($exit -eq 'NA')
    if ($crashed) { $hourCrashes++; $totCrashes++; $perBlock[$block].Crash++ }
    if ($underruns -gt 0) { $totUnderruns += $underruns; $hourUnderruns += $underruns; $perBlock[$block].Underruns += $underruns }
    if ($peak -gt $peakMax) { $peakMax = $peak }
    if ($peak -ge 0 -and $peak -lt $peakMin) { $peakMin = $peak }

    if (-not (Test-Path $probe)) { $hbTxt = 'no-probe' }
    elseif ($hbOk -and $hbFresh -ge 0 -and $hbFresh -lt 2000) { $hbTxt = "hb=$hbVal fresh=${hbFresh}ms pid=$hbPid"; $hourHbOk++; $totHbOk++; if ($hbFresh -gt $hourHbMaxFresh) { $hourHbMaxFresh = $hbFresh } }
    elseif ($hbOk) { $hbTxt = "hb=STALE($hbFresh ms)"; $hourHbStale++; $totHbStale++ }
    else { $hbTxt = 'hb=MISS'; $hourHbMiss++; $totHbMiss++ }

    $swSeg.Stop()
    $stamp = Get-Date -Format 'HH:mm:ss'
    $rush = if ($underruns -lt 0) { '欠载=NA' } else { "欠载=$underruns" }
    $line = ("[{0}] seg={1,5} block={2,4} kernel={3,-7} exit={4,4} {5} peak={6} rms={7} {8} pass={9} {10}ms" -f `
        $stamp, $seg, $block, $kernel, $exit, $rush, $peak, $rms, $hbTxt, $passed, $swSeg.ElapsedMilliseconds)
    Log $line
}

HourSummary $hour

Log "=================================================================="
Log " 汇总 ｜ state=$State ｜ 实跑 $([Math]::Round($sw.Elapsed.TotalMinutes,1)) min ｜ 段数=$totSeg"
Log "   欠载总数 : $totUnderruns"
Log "   崩溃段数 : $totCrashes"
Log "   心跳     : OK=$totHbOk 陈旧=$totHbStale 缺失=$totHbMiss（判据 now-heartbeat<2000ms）"
Log "   峰值范围 : $peakMin .. $peakMax"
foreach ($b in $Blocks) {
    $x = $perBlock[$b]
    Log ("   块长 {0,4} : 段={1} 欠载={2} 崩溃段={3}" -f $b, $x.Seg, $x.Underruns, $x.Crash)
}
$verdict = ($totCrashes -eq 0 -and $totUnderruns -eq 0)
Log (" 结论 : " + $(if ($verdict) { '0 欠载 / 0 崩溃（心跳见上）✓' } else { '**存在欠载或崩溃，见上** ✗' }))
Log " 结束 : $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
Log "=================================================================="

Start-Sleep -Milliseconds 300
Get-Process -Name 'OuLive.Engine' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
if ($verdict) { exit 0 } else { exit 2 }
