# 设置 OpenUtauLive 的歌词表（**推荐方式** ✓）
#
# 以前的做法是把歌词表塞进用户环境变量 `OULIVE_LYRICS` ✗ —— 换歌要粘贴一条上百项的
# 巨长字符串，一错就整条表乱 ✓（用户实际遇到："原本的歌词表还在呢" ✓）。
#
# 现在引擎与插件都**优先读文件** ✓：
#   %LOCALAPPDATA%\OpenUtauLive\lyrics.txt
# ⇒ 本脚本就是"把歌词转成表并写进那个文件" ✓，**文件优先于环境变量** ⇒ 旧环境变量自动失效 ✓。
#
# 用法：
#   powershell -NoProfile -File tools\set-lyrics.ps1 -Text "くらいくらいの せかいから …"
#   powershell -NoProfile -File tools\set-lyrics.ps1 -LyricsFile D:\某处\歌词.txt
#   powershell -NoProfile -File tools\set-lyrics.ps1 -Show        # 只看当前表
#
# 可选参数：
#   -Voicebank <目录>   音源目录（默认用 OULIVE_VOICEBANK 或单独音那台 ✓）
#   -DryRun             只显示结果，不写文件

param(
    [string]$Text = '',
    [string]$LyricsFile = '',
    [switch]$Show,
    [switch]$DryRun,
    [string]$Voicebank = ''
)

$ErrorActionPreference = 'Stop'
$tableFile = Join-Path $env:LOCALAPPDATA 'OpenUtauLive\lyrics.txt'

function Show-Table {
    if (-not (Test-Path $tableFile)) {
        Write-Host "  当前没有歌词表文件：$tableFile" -ForegroundColor Yellow
        return
    }
    $lines = Get-Content $tableFile -Encoding UTF8 | Where-Object { $_.Trim().Length -gt 0 }
    Write-Host "  当前歌词表：$tableFile" -ForegroundColor Cyan
    Write-Host "  共 $($lines.Count) 项："
    Write-Host ("    " + (($lines | Select-Object -First 24) -join ' | ') + $(if ($lines.Count -gt 24) { ' …' } else { '' }))
}

if ($Show) { Show-Table; exit 0 }

if (-not $Text -and -not $LyricsFile) {
    Write-Host "请给 -Text ""歌词…"" 或 -LyricsFile <文件>，或 -Show 查看当前表。" -ForegroundColor Yellow
    exit 2
}

if ($LyricsFile) {
    if (-not (Test-Path $LyricsFile)) { Write-Host "找不到歌词文件：$LyricsFile" -ForegroundColor Red; exit 2 }
    $Text = (Get-Content $LyricsFile -Raw -Encoding UTF8)
}

if (-not $Voicebank) {
    $Voicebank = $env:OULIVE_VOICEBANK
    if (-not $Voicebank) { $Voicebank = 'D:\OpenUtau-win-x64\Singers\重音テト単独音' }
}

$tool = Join-Path $PSScriptRoot 'lyrics-to-lyric-table.ps1'
$tmp = Join-Path $env:TEMP ("oulive_table_{0}.txt" -f ([guid]::NewGuid().ToString('N')))

Write-Host "== 1) 生成歌词表 ==" -ForegroundColor Cyan
Write-Host "  音源（决定裸假名 vs VCV）：$Voicebank"
if ($Voicebank -match 'NurseRobot' -or $Voicebank -match 'VCV') {
    Write-Host "  ⚠ 这看着像 VCV 音源 ⇒ 表会带前元音（- く / u ら）✓；单独音音源才是裸假名 ✓" -ForegroundColor Yellow
}
Write-Host "  （来自 OULIVE_VOICEBANK；可用 -Voicebank 指定 ✓）"
& powershell -NoProfile -File $tool -Text $Text -Voicebank $Voicebank -Out $tmp

if (-not (Test-Path $tmp)) { Write-Host "生成失败 ✗" -ForegroundColor Red; exit 1 }
$table = (Get-Content $tmp -Encoding UTF8 | Where-Object { $_ -match '\|' } | Select-Object -First 1).Trim()
$entries = $table -split '\|'

Write-Host ""
Write-Host "== 2) 写入歌词表文件 ==" -ForegroundColor Cyan
Write-Host "  目标：$tableFile"
Write-Host "  项数：$($entries.Count)"
if ($DryRun) {
    Write-Host "  （-DryRun：未写入 ✓）" -ForegroundColor Yellow
    Write-Host ("  前 12 项：" + (($entries | Select-Object -First 12) -join ' | '))
    Remove-Item $tmp -Force -ErrorAction SilentlyContinue
    exit 0
}

$dir = Split-Path $tableFile -Parent
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
# **一行一个音素** ⇒ 最好维护 ✓（引擎与插件都接受 `|` 或换行 ✓）
[System.IO.File]::WriteAllText($tableFile, ($entries -join "`r`n"), (New-Object System.Text.UTF8Encoding -ArgumentList $false))
Remove-Item $tmp -Force -ErrorAction SilentlyContinue

Write-Host "  已写入 ✓（$($entries.Count) 行）"
Write-Host ""
Write-Host "== 3) 重新生成对照表（区间值）==" -ForegroundColor Cyan
$gen = Join-Path $PSScriptRoot 'gen-tables.ps1'
if (Test-Path $gen) {
    & powershell -NoProfile -File $gen -TableFile $tableFile 2>&1 | Select-Object -Last 7 | ForEach-Object { Write-Host "  $_" }
} else {
    Write-Host "  （找不到 gen-tables.ps1，跳过）" -ForegroundColor Yellow
}
Write-Host ""
Write-Host "== 4) 生效方式 ==" -ForegroundColor Cyan
Write-Host "  * FL 里的插件在**启动时**读这个文件 ⇒ **完全重启 FL** 才会生效 ✓" -ForegroundColor Yellow
Write-Host "  * 旧的 OULIVE_LYRICS 环境变量会被**自动忽略** ✓（文件优先 ✓），不必去删它"
Write-Host "  * 查看当前表：powershell -NoProfile -File tools\set-lyrics.ps1 -Show"
