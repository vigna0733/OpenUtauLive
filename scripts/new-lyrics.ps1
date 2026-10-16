# new-lyrics.ps1 —— K5 B4 迁移工具：把环境变量 OULIVE_LYRICS 转成一份"新格式"表文件
#
# 背景（R5 兼容语义）：表文件默认名仍是 `lyrics.txt`；"新格式"只是同一份文件带上
# `#!oulive-table 1` 表头。本脚本把旧的 env 写法（逗号 / 顿号 / 旧表 `|` / 换行分隔）
# 一次性迁移成新格式文本，方便接着手改、跑校验器、再重启 FL。
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\new-lyrics.ps1 -Path lyrics.txt -FromEnv
#   （文件已存在时加 -Force 才覆盖；覆盖前自动备份为 <Path>.bak）
#
# 只做"迁移"这一件事：不读音源、不查 oto、不改其它文件（迁移后请跑 scripts\check-lyrics.ps1）。

param(
    [Parameter(Mandatory = $true)][string]$Path,
    [switch]$FromEnv,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

if (-not $FromEnv) {
    Write-Host '本工具只支持 -FromEnv（迁移 OULIVE_LYRICS）。用法：' -ForegroundColor Yellow
    Write-Host '  powershell -NoProfile -ExecutionPolicy Bypass -File scripts\new-lyrics.ps1 -Path lyrics.txt -FromEnv'
    exit 2
}

$src = $env:OULIVE_LYRICS
if ([string]::IsNullOrWhiteSpace($src)) {
    Write-Host '环境变量 OULIVE_LYRICS 为空/未设置 —— 无可迁移内容。' -ForegroundColor Red
    exit 1
}

# 分隔：逗号 / 顿号 / 旧表 `|` / 换行（一次覆盖新旧两种写法）
$items = @($src -split '[,、|\r\n]+' | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
if ($items.Count -eq 0) {
    Write-Host 'OULIVE_LYRICS 里没有可用条目。' -ForegroundColor Red
    exit 1
}

$full = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
if (Test-Path -LiteralPath $full) {
    if (-not $Force) {
        Write-Host "文件已存在：$full（要覆盖请加 -Force；覆盖前会自动备份 .bak）" -ForegroundColor Yellow
        exit 1
    }
    Copy-Item -LiteralPath $full -Destination "$full.bak" -Force
    Write-Host "已备份旧表 → $full.bak" -ForegroundColor Yellow
}

$out = New-Object System.Collections.ArrayList
[void]$out.Add('#!oulive-table 1')
[void]$out.Add('# 由 scripts\new-lyrics.ps1 -FromEnv 迁移生成（K5 B4）。改文件后**重启 FL** 才生效（R8）。')
[void]$out.Add('')
[void]$out.Add('[meta]')
[void]$out.Add('name = migrated-from-OULIVE_LYRICS')
[void]$out.Add('')
[void]$out.Add('[table]')
foreach ($it in $items) { [void]$out.Add($it) }

# 写出：UTF-8 **带 BOM**（表文件两端都对 BOM 免疫；带 BOM 更保险 —— V100）
[System.IO.File]::WriteAllLines($full, [string[]]$out.ToArray(), (New-Object System.Text.UTF8Encoding($true)))
Write-Host "已写入 $($items.Count) 项 → $full" -ForegroundColor Green
Write-Host "接着校验：powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check-lyrics.ps1 $full"
