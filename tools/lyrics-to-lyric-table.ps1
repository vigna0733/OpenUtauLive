# 把日文歌词转换成 OpenUtauLive 的歌词表（VCV 音源格式）
#
# 用法：
#   powershell -NoProfile -File tools\lyrics-to-lyric-table.ps1 -Text "ずっと　見ています" [-Voicebank <目录>] [-Out <文件>]
#
# 它做四件事：
#   1. 片假名 → 平假名（音源的别名都是平假名）；
#   2. 拆成音素（处理 っ / ゃゅょ / ん / 空格 / 长音符）；
#   3. 按 VCV 规则给每个音素补上"前一个元音"（句首或停顿后用 `-`）；
#   4. **核对音源里是否真有这个别名**，缺的明确报出来（否则运行时会静默走兜底）。
#
# 输出：可直接设为 OULIVE_LYRICS 的字符串（用 | 分隔），以及逐音对照表。
param(
    [Parameter(Mandatory = $true)][string]$Text,
    [string]$Voicebank = 'D:\OpenUtau-win-x64\Singers\NurseRobotTypeT_Sugar',
    [string]$Out = '',
    [ValidateSet('Auto','Cv','Vcv')][string]$Mode = 'Auto'
)

$ErrorActionPreference = 'Stop'

# ---------------------------------------------------------------- 音源别名
$enc = [System.Text.Encoding]::GetEncoding(932)
$aliases = New-Object System.Collections.Generic.HashSet[string]
Get-ChildItem $Voicebank -Recurse -Filter 'oto.ini' | ForEach-Object {
    foreach ($line in [System.IO.File]::ReadAllLines($_.FullName, $enc)) {
        $eq = $line.IndexOf('=')
        if ($eq -lt 0) { continue }
        $head = $line.Substring($eq + 1)
        $comma = $head.IndexOf(',')
        if ($comma -lt 0) { continue }
        # 别名去掉音高后缀（B3 / D#4 / G4 …）
        $name = ($head.Substring(0, $comma) -replace '\s*[A-G]#?\d$', '').Trim()
        if ($name) { [void]$aliases.Add($name) }
    }
}
Write-Host "[音源] $Voicebank ⇒ 去重后的音节名 $($aliases.Count) 个"

# ---------------------------------------------------------------- 假名 → 元音
# 只列常用音；缺的会明确报"未收录"而不是猜。
$kanaVowel = @{}
$rows = @{
    'a' = 'あかがさざただなはばぱまやらわゃぁアカガサザタダナハバパマヤラワャァ'
    'i' = 'いきぎしじちぢにひびぴみりゐイキギシジチヂニヒビピミリヰ'
    'u' = 'うくぐすずつづぬふぶぷむゆるゔゥウクグスズツヅヌフブプムユルヴ'
    'e' = 'えけげせぜてでねへべぺめれゑエケゲセゼテデネヘベペメレヱ'
    'o' = 'おこごそぞとどのほぼぽもよろをぉオコゴソゾトドノホボポモヨロヲォ'
}
foreach ($v in $rows.Keys) { foreach ($ch in $rows[$v].ToCharArray()) { $kanaVowel[[string]$ch] = $v } }
# 小写假名依附于前一个音素（拗音），不单独成拍
$smallKana = 'ゃゅょぁぃぅぇぉャュョァィゥェォ'

# ---------------------------------------------------------------- 片假名 → 平假名
function Convert-KatakanaToHiragana([string]$s) {
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $s.ToCharArray()) {
        $code = [int][char]$ch
        # 片假名 ァ(30A1)..ヶ(30F6) → 平假名（-0x60）
        if ($code -ge 0x30A1 -and $code -le 0x30F6) { [void]$sb.Append([char]($code - 0x60)) }
        else { [void]$sb.Append($ch) }
    }
    return $sb.ToString()
}

# ---------------------------------------------------------------- 拆音素
$text = Convert-KatakanaToHiragana $Text
$moras = New-Object System.Collections.Generic.List[object]   # @{ Kana; Vowel; IsRest; Raw }
$i = 0
while ($i -lt $text.Length) {
    $ch = [string]$text[$i]
    if ($ch -eq '　' -or $ch -eq ' ' -or $ch -eq "`n" -or $ch -eq "`r" -or $ch -eq '、' -or $ch -eq '。') {
        $moras.Add(@{ Kana = ''; Vowel = ''; IsRest = $true; Raw = $ch })
        $i++
        continue
    }
    # 拗音：假名 + 小写假名 合成一个音素（如 きゃ）
    $kana = $ch
    if (($i + 1) -lt $text.Length -and $smallKana.Contains([string]$text[$i + 1]) -and $ch -ne 'っ') {
        $kana = $ch + [string]$text[$i + 1]
        $i++
    }
    $vowel = ''
    if ($kanaVowel.ContainsKey($ch)) { $vowel = $kanaVowel[$ch] }
    elseif ($kanaVowel.ContainsKey([string]$kana[0])) { $vowel = $kanaVowel[[string]$kana[0]] }
    if ($ch -eq 'っ') { $vowel = 'っ' }        # 促音：不成元音，但占据一个音素位置
    elseif ($ch -eq 'ん') { $vowel = 'n' }     # 拨音
    $moras.Add(@{ Kana = $kana; Vowel = $vowel; IsRest = $false; Raw = $kana })
    $i++
}

# ---------------------------------------------------------------- 补 VCV 上下文并核对
$entries = New-Object System.Collections.Generic.List[string]
$plan = New-Object System.Collections.Generic.List[string]
$missing = New-Object System.Collections.Generic.List[string]
$context = '-'            # 句首/停顿后 = 静音
$lastVowel = ''
foreach ($m in $moras) {
    if ($m.IsRest) { $context = '-'; continue }
    $kana = $m.Kana
    # **单独音（CV）模式**：只用**裸假名**（`さ`）✓，不带前元音 —— 单独音音源就是这么用的 ✓。
    # 自动判定：如果这个音源里**存在该假名的裸别名**，就按单独音处理 ✓
    # （VCV 音源通常没有裸假名 ⇒ 自动走 VCV 分支 ✓）。可用 -Mode Cv/Vcv 强制。
    $cvMode = ($Mode -eq 'Cv') -or (($Mode -eq 'Auto') -and $aliases.Contains($kana))
    if ($cvMode) {
        $candidates = @($kana)
    } else {
    $candidates = @()
    if ($context -eq '-') {
        $candidates += "- $kana"
        if ($lastVowel -and $lastVowel -ne 'っ') { $candidates += "$lastVowel $kana" }
    } else {
        $candidates += "$context $kana"
        if ($context -ne $lastVowel -and $lastVowel -and $lastVowel -ne 'っ') { $candidates += "$lastVowel $kana" }
        $candidates += "- $kana"
    }
    $candidates += $kana                       # CV 兜底
    }
    $picked = $candidates | Where-Object { $aliases.Contains($_) } | Select-Object -First 1
    if (-not $picked) {
        if ($kana -eq 'っ') {
            # 促音：音源里通常没有 `っ` 别名，而且它**本来就不该由音源表达** ——
            # 它是一次"堵住再放开"，应当用**演奏时的空隙**来唱（弹 ず → 停一下 → 弹 と）。
            # 所以**不进表**（进表会让后续音素与按键错位 ✗）。
            $plan.Add(('{0,-10} → （不占表位：此处停一下再弹下一个音）' -f $kana))
            continue
        }
        $missing.Add("$kana（上下文 $context）")
        $picked = "$context $kana"
        $mark = ' ✗ 音源里没有，需换写法'
    } else {
        $mark = ''
    }
    $entries.Add($picked)
    $plan.Add(('{0,-10} → {1}{2}' -f $kana, $picked, $mark))
    if ($m.Vowel -and $m.Vowel -ne 'っ') { $context = $m.Vowel }
    $lastVowel = $m.Vowel
}

# ---------------------------------------------------------------- 输出
$table = ($entries -join '|')
Write-Host ''
Write-Host '=== 逐音对照 ===' -ForegroundColor Cyan
$plan | ForEach-Object { Write-Host "  $_" }
Write-Host ''
Write-Host "=== 音素个数：$($entries.Count) ===" -ForegroundColor Cyan
if ($missing.Count -gt 0) {
    Write-Host "=== 音源里缺这些写法（共 $($missing.Count) 个）===" -ForegroundColor Yellow
    $missing | ForEach-Object { Write-Host "  $_" }
}
Write-Host ''
Write-Host '=== 歌词表（可直接设为 OULIVE_LYRICS）===' -ForegroundColor Green
Write-Host $table
Write-Host ''
Write-Host '=== PowerShell 设置命令 ===' -ForegroundColor Green
Write-Host ("[Environment]::SetEnvironmentVariable('OULIVE_LYRICS','{0}','User')" -f $table.Replace("'", "''"))
if ($Out) {
    [System.IO.File]::WriteAllLines($Out, @($table), (New-Object System.Text.UTF8Encoding -ArgumentList $true))
    Write-Host "（歌词表已写入 $Out）"
}
