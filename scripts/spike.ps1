#!/usr/bin/env pwsh
# 跑 M0 尖峰：协议自检 + 分析缓存预热 + 热路径延迟 + 分块等价性。
# 结果同时写入 artifacts/spike.md。
param(
    [string]$Configuration = 'Release',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'build.ps1') -Configuration $Configuration
}

Push-Location $root
try {
    & dotnet run --project (Join-Path $root 'tools\OuLive.Spike') -c $Configuration --no-build
    $code = $LASTEXITCODE
} finally {
    Pop-Location
}
exit $code
