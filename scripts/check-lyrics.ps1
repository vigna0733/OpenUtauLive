# check-lyrics.ps1 —— K5 F1 歌词/音素表校验器（只读；不修改任何文件）
#
# 与 engine/OuLive.Engine/TableLoader.cs **逐条同口径**（同一表头识别 / 段落名 /
# 键值 / 行内注释 / [table] 分列 / 1 基错误行号）；plugin/src/plugin.cpp 的
# ParseModernTable 是该 C# 的镜像移植 —— 三者在 K5-B1b 的 12 例同源集上逐行对齐。
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts\check-lyrics.ps1 <表文件>
#
# 输出：逐项诊断（头版本有无 / 段名合法性 / 条目数 / 首末项 / 分列数 / 注释行统计）
#       + （若有格式错误）1 基错误行号与原因。
# 退出码：0 = 通过（含 legacy 旧格式）/ 1 = 有错（格式错误 / 文件不存在）。
#
# 本工具**只读**（失效安全 V66）：从不写回用户表，绝不"自动修复"。

param(
    [Parameter(Mandatory = $true, Position = 0)][string]$Path
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

$Magic     = '#!oulive-table'
$Supported = 1
$Known     = @('meta', 'bind', 'table')

# 段落名：严格 `[name]`，name 仅字母/数字/`_`/`-`；否则 $null（移植 SectionName）。
function Get-SectionName([string]$t) {
    if ($t.Length -lt 3 -or $t[$t.Length - 1] -ne ']') { return $null }
    $inner = $t.Substring(1, $t.Length - 2)
    if ($inner.Length -eq 0) { return $null }
    foreach ($c in $inner.ToCharArray()) {
        if (-not ([char]::IsLetterOrDigit($c) -or $c -eq '_' -or $c -eq '-')) { return $null }
    }
    return $inner.ToLowerInvariant()
}

# 行内注释：第一个"行首或空白之后"的 `#` 起截断（移植 StripInlineComment）。
function Remove-InlineComment([string]$s) {
    for ($i = 0; $i -lt $s.Length; $i++) {
        if ($s[$i] -eq '#' -and ($i -eq 0 -or [char]::IsWhiteSpace($s[$i - 1]))) { return $s.Substring(0, $i) }
    }
    return $s
}

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    Write-Host "结果：**找不到文件**：$Path" -ForegroundColor Red
    Write-Host '（退出码 1）'
    exit 1
}
$full = (Resolve-Path -LiteralPath $Path).Path
Write-Host "== check-lyrics：$full =="

# 读文件：与引擎 File.ReadAllText(path, UTF8) 一致（自动剥 BOM）；再防御一次 \uFEFF。
$raw = [System.IO.File]::ReadAllText($full, [System.Text.Encoding]::UTF8)
if ($raw.Length -gt 0 -and $raw[0] -eq [char]0xFEFF) { $raw = $raw.Substring(1) }
$lines = $raw.Split([char]10)

# ---- TryReadHeader：第一条非空、非注释行是否为表头 ----
$version = 0; $headerLine = ''; $isModern = $false
foreach ($ln in $lines) {
    $t = $ln.TrimEnd([char]13).Trim()
    if ($t.Length -eq 0) { continue }
    if ($t.StartsWith($Magic, [System.StringComparison]::Ordinal)) {
        $headerLine = $t
        $rest = $t.Substring($Magic.Length).Trim()
        $v = 0
        if ([int]::TryParse($rest, [ref]$v)) { $version = $v } else { $version = -1 }
        $isModern = $true
        break
    }
    if ($t[0] -eq '#') { continue }   # 前导注释：跳过
    break                              # 第一个实体行不是表头 ⇒ legacy
}

# ---- legacy 裸列表（Program.cs: raw.Split('|','\n','\r') 去空 + Trim）----
if (-not $isModern) {
    $items = New-Object System.Collections.ArrayList
    foreach ($chunk in ($raw -split '[|\r\n]')) {
        $c = $chunk.Trim()
        if ($c.Length -gt 0) { [void]$items.Add($c) }
    }
    Write-Host '格式：legacy 裸列表（无 `#!oulive-table` 表头 ⇒ 引擎/插件走 legacy 路径）'
    if ($items.Count -gt 0) {
        Write-Host ("条目：{0} 项（首项「{1}」、末项「{2}」）" -f $items.Count, $items[0], $items[$items.Count - 1])
    } else {
        Write-Host '条目：0 项（空表 ⇒ 引擎/插件回退默认「a」）'
    }
    Write-Host '注释：0（legacy 里 `#` 是音素本身，不是注释）'
    Write-Host '结果：通过（legacy 旧格式；非新格式，不影响取词）✓' -ForegroundColor Green
    Write-Host '（退出码 0）'
    exit 0
}

# ---- ParseModern：新格式逐段解析 ----
$headerLineNo = -1
$section      = ''
$sections     = New-Object System.Collections.ArrayList
$diag         = New-Object System.Collections.ArrayList
$rows         = New-Object System.Collections.ArrayList
$metaKeys     = @{}
$bindKeys     = @{}
$fullComments = 0
$inlineCount  = 0
$errLine      = -1
$errMsg       = ''

for ($i = 0; $i -lt $lines.Length; $i++) {
    $lineNo = $i + 1
    $t = $lines[$i].TrimEnd([char]13).Trim()
    if ($t.Length -eq 0) { continue }

    if ($headerLineNo -lt 0 -and $t.StartsWith($Magic, [System.StringComparison]::Ordinal)) { $headerLineNo = $lineNo; continue }
    if ($t[0] -eq '#' -and -not $t.StartsWith('#!', [System.StringComparison]::Ordinal)) { $fullComments++; continue }

    if ($t[0] -eq '[') {                                     # 段落头（严格 `[name]`）
        $name = Get-SectionName $t
        if ($null -eq $name) {
            $errLine = $lineNo; $errMsg = "段落名格式非法：``$t``（应为 [meta] / [bind] / [table]）"; break
        }
        if ($Known -notcontains $name) {
            $errLine = $lineNo; $errMsg = "未知段落 ``[$name]``（本引擎认识：[meta] / [bind] / [table]）"; break
        }
        $section = $name
        if ($sections -contains $name) { [void]$diag.Add("第 $lineNo 行：段落 [$name] 重复出现（后段内容并入前段）") }
        else { [void]$sections.Add($name) }
        continue
    }

    if ($section -eq 'meta' -or $section -eq 'bind') {       # `键 = 值`
        $eq = $t.IndexOf('=')
        if ($eq -le 0) { $errLine = $lineNo; $errMsg = "[$section] 段应为 ``键 = 值``：``$t``"; break }
        $key = $t.Substring(0, $eq).Trim()
        if ($key.Length -eq 0) { $errLine = $lineNo; $errMsg = "[$section] 段的键为空：``$t``"; break }
        $valueRaw = $t.Substring($eq + 1)
        $stripped = Remove-InlineComment $valueRaw
        if ($stripped.Length -ne $valueRaw.Length) { $inlineCount++ }
        if ($section -eq 'meta') { $dict = $metaKeys } else { $dict = $bindKeys }
        if ($dict.ContainsKey($key)) { [void]$diag.Add("第 $lineNo 行：[$section] 键 ``$key`` 重复（后值覆盖前值）") }
        $dict[$key] = $stripped.Trim()
        continue
    }

    if ($section -eq 'table') {                              # 每行 = 一条歌词；`|` 分列（无 `|` 时 TAB）
        if ($t.IndexOf('|') -ge 0) { $cols = @($t.Split([char]124) | ForEach-Object { $_.Trim() }) }
        else { $cols = @($t.Split([char]9) | ForEach-Object { $_.Trim() }) }
        if ($cols.Count -eq 0 -or $cols[0].Length -eq 0) {
            $errLine = $lineNo; $errMsg = "表条目的歌词列（第一列）为空：``$t``"; break
        }
        [void]$rows.Add([pscustomobject]@{ Line = $lineNo; Cols = $cols })
        continue
    }

    $errLine = $lineNo; $errMsg = "内容出现在任何段落之前：``$t``（应写在 [meta] / [bind] / [table] 段内）"; break
}

if ($errLine -lt 0) {
    if ($headerLineNo -lt 0) { $errLine = 1; $errMsg = "找不到表头行 ``$Magic $Supported``" }
    elseif ($version -ne $Supported) { $errLine = $headerLineNo; $errMsg = "表头版本不支持：``$headerLine``（本引擎只认 ``$Magic $Supported``）" }
}

# ---- 逐项诊断输出 ----
$verText = if ($version -eq -1) { '版本号缺失/非法' } else { "版本 $version" }
Write-Host "格式：新格式（表头 ``$headerLine``，$verText，第 $headerLineNo 行）"
if ($sections.Count -gt 0) { Write-Host ("段：{0}（{1} 段，段名均合法）" -f (($sections -join ' / '), $sections.Count)) }
else { Write-Host '段：无（表头之后尚无任何段落头）' }
Write-Host ("[meta]：{0} 项；[bind]：{1} 项" -f $metaKeys.Count, $bindKeys.Count)
if ($rows.Count -gt 0) {
    $colCounts = @($rows | ForEach-Object { $_.Cols.Count } | Sort-Object -Unique)
    Write-Host ("首末：第 {0} 行「{1}」 … 第 {2} 行「{3}」" -f $rows[0].Line, $rows[0].Cols[0], $rows[$rows.Count - 1].Line, $rows[$rows.Count - 1].Cols[0])
    Write-Host ("分列：列数集合 = {{{0}}}；首项 {1} 列 / 末项 {2} 列" -f (($colCounts -join ',')), $rows[0].Cols.Count, $rows[$rows.Count - 1].Cols.Count)
    Write-Host ("条目：{0} 项" -f $rows.Count)
} else {
    Write-Host '条目：0 项（空表 [table] ⇒ 引擎/插件用默认「a」；不是错误）'
}
Write-Host ("注释：整行 {0} 行；行内注释 {1} 处" -f $fullComments, $inlineCount)
if ($diag.Count -gt 0) { foreach ($d in $diag) { Write-Host "诊断：$d" } } else { Write-Host '诊断：无' }

if ($errLine -lt 0) {
    Write-Host '结果：通过 ✓（与引擎 TableLoader / 插件解析器同口径）' -ForegroundColor Green
    Write-Host '（退出码 0）'
    exit 0
} else {
    Write-Host "结果：**格式错误**（第 $errLine 行）：$errMsg" -ForegroundColor Red
    Write-Host '      引擎与插件在同口径下会拒绝加载本文件（保留默认「a」）——修复后重跑本工具。'
    Write-Host '（退出码 1）'
    exit 1
}
