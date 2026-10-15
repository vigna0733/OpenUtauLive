#!/usr/bin/env pwsh
# 构建全部 .NET 项目（顺序 = 依赖顺序）。
param(
    [string]$Configuration = 'Release',
    [string]$OpenUtauDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$projects = @(
    'shared\OuLive.Protocol\OuLive.Protocol.csproj',
    'engine\OuLive.Synth\OuLive.Synth.csproj',
    'engine\OuLive.Render\OuLive.Render.csproj',
    'engine\OuLive.OpenUtau\OuLive.OpenUtau.csproj',
    'engine\OuLive.Engine\OuLive.Engine.csproj',
    'tools\OuLive.Spike\OuLive.Spike.csproj',
    'tools\OuLive.SynthSpike\OuLive.SynthSpike.csproj'
)

$extra = @()
if ($OpenUtauDir) { $extra += "-p:OpenUtauDir=$OpenUtauDir" }

foreach ($project in $projects) {
    $path = Join-Path $root $project
    Write-Host "==> $project" -ForegroundColor Cyan
    & dotnet build $path -c $Configuration --nologo -v minimal @extra
    if ($LASTEXITCODE -ne 0) { throw "构建失败：$project" }
}

Write-Host "全部构建完成（$Configuration）" -ForegroundColor Green
