#!/usr/bin/env pwsh
# ABI 校验：把 C 头（shared/include/ou_live_protocol.h）的结构体布局与 C# 镜像逐行比对。
# 这正是 docs/03-risk-register.md 里 R-01 的"验证方式"之一：布局漂移必须在这里失败，而不是在音频线程上。
param(
    [string]$Configuration = 'Release',
    [string]$Compiler
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null

if (-not $Compiler) {
    # 注意：.c 文件要用 gcc（或 clang）编译；g++ 会把 .c 当 C++ 处理，_Static_assert 会失败
    foreach ($name in @('gcc', 'clang', 'cc')) {
        $cmd = Get-Command $name -ErrorAction SilentlyContinue
        if ($cmd) { $Compiler = $cmd.Source; break }
    }
    if (-not $Compiler -and (Test-Path 'C:\MinGW\bin\gcc.exe')) { $Compiler = 'C:\MinGW\bin\gcc.exe' }
    if (-not $Compiler) { throw '找不到 C 编译器（gcc/clang）；请用 -Compiler 指定。' }
}

$exe = Join-Path $artifacts 'abi_check.exe'
Write-Host "==> 编译 C 侧校验程序（$Compiler）" -ForegroundColor Cyan
& $Compiler -x c -std=c11 -Wall -Wextra -I (Join-Path $root 'shared\include') (Join-Path $root 'shared\abi_check.c') -o $exe
if ($LASTEXITCODE -ne 0) { throw 'C 侧编译失败' }

$cLines = & $exe
Write-Host "==> 读取 C# 侧布局（dotnet run --abi）" -ForegroundColor Cyan
$csRaw = & dotnet run --project (Join-Path $root 'tools\OuLive.Spike') -c $Configuration -- --abi
if ($LASTEXITCODE -ne 0) { throw 'C# 侧取值失败' }

$cs = @{}
foreach ($line in $csRaw) {
    if ($line -match '^(sizeof|offset|layout)\.(\S+)\s+(\d+)\s*$') {
        $cs[$Matches[1] + '.' + $Matches[2]] = $Matches[3]
    }
}

$fail = 0
$checked = 0
foreach ($line in $cLines) {
    if ($line -notmatch '^(\S+)\s+(\d+)\s*$') { continue }
    $key = $Matches[1]
    $cValue = $Matches[2]
    $checked++
    if (-not $cs.ContainsKey($key)) {
        Write-Host ("  ?? {0}: C={1}，C# 侧缺失" -f $key, $cValue) -ForegroundColor Yellow
        $fail++
        continue
    }
    if ($cs[$key] -ne $cValue) {
        Write-Host ("  XX {0}: C={1} C#={2}" -f $key, $cValue, $cs[$key]) -ForegroundColor Red
        $fail++
    }
    else {
        Write-Host ("  ok {0} = {1}" -f $key, $cValue) -ForegroundColor DarkGray
    }
}

Write-Host ""
if ($fail -eq 0) {
    Write-Host "ABI 校验通过：$checked 项全部一致" -ForegroundColor Green
    exit 0
}
throw "ABI 校验失败：$fail / $checked 项不一致（改协议时请同步 C 头、C# 镜像与 docs/01-ipc-protocol.md）"
