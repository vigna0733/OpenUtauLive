# 生成两张对照表（区间值）：插件旋钮 Lyric、CC 20
# 原则：**全部用 -f 格式化**，不在字符串里嵌套 $() —— 之前反复被 PowerShell 的嵌套引号坑。
param(
    [string]$TableFile = 'D:\openUTAULive\artifacts\歌词表_新.txt',
    [string]$OutDir = 'D:\openUTAULive\artifacts'
)
$ErrorActionPreference = 'Stop'

$raw = Get-Content $TableFile -Raw -Encoding UTF8
# 两种格式都接受：`|` 分隔，或 **一行一个**（歌词文件就是一行一个）
$e = @($raw -split "[|`r`n]" | ForEach-Object { $_.Trim() } | Where-Object { $_.Length -gt 0 })
$N = $e.Count
if ($N -le 0) { throw ('lyric table empty: ' + $TableFile) }

$byIdx = @{}
for ($c = 0; $c -le 127; $c++) {
    $k = [int][math]::Round($c / 127.0 * ($N - 1))
    if (-not $byIdx.ContainsKey($k)) { $byIdx[$k] = New-Object System.Collections.Generic.List[int] }
    $byIdx[$k].Add($c)
}

$half = [int][math]::Ceiling($N / 2)

# ---------------- (1) knob table ----------------
$L = New-Object System.Collections.Generic.List[string]
$L.Add('# 插件旋钮 Lyric 到音素对照表（区间值）')
$L.Add('')
$L.Add(('- 表共 **{0}** 项；旋钮行程 0.0000 到 1.0000' -f $N))
$L.Add('- **0 = 不指定**，照旧按顺序消耗（只有恰好 0 才是这个意思）')
$L.Add(('- 其余行程按均分区间选中：下标 = floor((值 - 0.0005) / 0.9995 * {0})' -f $N))
$L.Add(('- 每项宽度只有 **{0}**，值必须落在区间内（画包络时留意）' -f [math]::Round(0.9995 / $N, 4)))
$L.Add('- 下表是闭开区间 [下限, 上限)；中值是最保险的落点')
$L.Add('- 精度不够时请改用 CC 20（整数 0-127，见另一张表），它每项可用多个整数值')
$L.Add('')
$L.Add('| 序号 | 音素 | 区间下限 | 区间上限 | 中值 | 序号 | 音素 | 区间下限 | 区间上限 | 中值 |')
$L.Add('|---|---|---|---|---|---|---|---|---|---|')
for ($i = 0; $i -lt $half; $i++) {
    $lo  = [math]::Round(0.0005 + 0.9995 * $i / $N, 4)
    $hi  = [math]::Round(0.0005 + 0.9995 * ($i + 1) / $N, 4)
    $mid = [math]::Round(($lo + $hi) / 2, 4)
    $j = $i + $half
    if ($j -lt $N) {
        $lo2  = [math]::Round(0.0005 + 0.9995 * $j / $N, 4)
        $hi2  = [math]::Round(0.0005 + 0.9995 * ($j + 1) / $N, 4)
        $mid2 = [math]::Round(($lo2 + $hi2) / 2, 4)
        $L.Add(('| {0} | {1} | **{2}** | {3} | {4} | {5} | {6} | **{7}** | {8} | {9} |' -f ($i + 1), $e[$i], $lo, $hi, $mid, ($j + 1), $e[$j], $lo2, $hi2, $mid2))
    } else {
        $L.Add(('| {0} | {1} | **{2}** | {3} | {4} |  |  |  |  |  |' -f ($i + 1), $e[$i], $lo, $hi, $mid))
    }
}
[System.IO.File]::WriteAllText((Join-Path $OutDir 'Lyric旋钮值对照表.md'), ($L -join "`r`n"), (New-Object System.Text.UTF8Encoding -ArgumentList $false))

# ---------------- (2) CC table ----------------
$C = New-Object System.Collections.Generic.List[string]
$C.Add('# CC 20（歌词选择）到音素对照表（可用整数值）')
$C.Add('')
$C.Add(('- 表共 **{0}** 项；CC 值 0 到 127' -f $N))
$C.Add(('- 规则：下标 = round(CC值 / 127 * ({0} - 1))' -f $N))
$C.Add('- 下表直接列出每个音素可用的 CC 值（可能多个，任选其一）')
$C.Add('- CC 是整数，不存在落在区间外的问题，比旋钮好画')
$C.Add('')
$C.Add('| 序号 | 音素 | 可用 CC 值 | 序号 | 音素 | 可用 CC 值 |')
$C.Add('|---|---|---|---|---|---|')
for ($i = 0; $i -lt $half; $i++) {
    $av = if ($byIdx.ContainsKey($i)) { ($byIdx[$i] -join ', ') } else { '-' }
    $j = $i + $half
    if ($j -lt $N) {
        $bv = if ($byIdx.ContainsKey($j)) { ($byIdx[$j] -join ', ') } else { '-' }
        $C.Add(('| {0} | {1} | **{2}** | {3} | {4} | **{5}** |' -f ($i + 1), $e[$i], $av, ($j + 1), $e[$j], $bv))
    } else {
        $C.Add(('| {0} | {1} | **{2}** |  |  |  |' -f ($i + 1), $e[$i], $av))
    }
}
[System.IO.File]::WriteAllText((Join-Path $OutDir 'CC20_音素对照表.md'), ($C -join "`r`n"), (New-Object System.Text.UTF8Encoding -ArgumentList $false))

Write-Host '== generated =='
Write-Host ('  knob: ' + (Join-Path $OutDir 'Lyric旋钮值对照表.md'))
Write-Host ('  cc  : ' + (Join-Path $OutDir 'CC20_音素对照表.md'))
Write-Host ''
Write-Host '== spot check (mid value should map back to the same index) =='
foreach ($i in @(1, 49, 63, 92)) {
    if ($i -gt $N) { continue }
    $lo   = [math]::Round(0.0005 + 0.9995 * ($i - 1) / $N, 4)
    $hi   = [math]::Round(0.0005 + 0.9995 * $i / $N, 4)
    $mid  = [math]::Round(($lo + $hi) / 2, 4)
    $back = [int][math]::Floor(($mid - 0.0005) / 0.9995 * $N)
    $cc   = if ($byIdx.ContainsKey($i - 1)) { ($byIdx[$i - 1] -join ',') } else { '-' }
    $ok   = if ($back -eq ($i - 1)) { 'OK' } else { 'BAD' }
    Write-Host ('  item {0,2} {1}: knob [{2}, {3}) mid {4} -> idx {5} [{6}]  CC: {7}' -f $i, $e[$i - 1], $lo, $hi, $mid, $back, $ok, $cc)
}
