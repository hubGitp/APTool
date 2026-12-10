<#
.SYNOPSIS
    校验 WPF 主题资源字典：XML 格式、x:Key 定义与引用一致性、文件头与换行规范。
.DESCRIPTION
    用于拦截「行号型批量编辑」造成的资源块丢失、文件头被压扁、引用悬空等回归。

    用法：
        powershell -NoProfile -ExecutionPolicy Bypass -File scripts/verify-themes.ps1

    退出码：0 = 全部通过；1 = 存在错误。
#>
[CmdletBinding()]
param(
    [string]$RepoRoot,
    [switch]$SkipGitCheck
)

$ErrorActionPreference = 'Stop'

if (-not $RepoRoot) {
    if ($PSScriptRoot) { $RepoRoot = Split-Path -Parent $PSScriptRoot }
    if (-not $RepoRoot) { $RepoRoot = (Get-Location).Path }
}
$RepoRoot = (Resolve-Path -LiteralPath $RepoRoot).Path

$script:errors = New-Object System.Collections.Generic.List[string]
$script:warns = New-Object System.Collections.Generic.List[string]

function Add-Error { param([string]$m) $script:errors.Add($m) }
function Add-Warn { param([string]$m) $script:warns.Add($m) }
function Get-RelPath {
    param([string]$Full)
    return $Full.Substring($RepoRoot.Length).TrimStart('\', '/')
}

$srcDir = Join-Path $RepoRoot 'src'
if (-not (Test-Path -LiteralPath $srcDir)) { $srcDir = $RepoRoot }

$files = @(Get-ChildItem -LiteralPath $srcDir -Recurse -Filter '*.xaml' -File -ErrorAction SilentlyContinue | Sort-Object FullName)
if ($files.Count -eq 0) { Add-Error "未找到任何 .xaml 文件（搜索根: $srcDir）" }

$keyDefs = @{}   # key -> string[]
$refs = New-Object System.Collections.Generic.List[object]
$texts = @{}     # rel -> raw text

foreach ($f in $files) {
    $rel = Get-RelPath $f.FullName
    $text = [System.Text.Encoding]::UTF8.GetString([System.IO.File]::ReadAllBytes($f.FullName))
    if ($text.Length -gt 0 -and $text[0] -eq [char]0xFEFF) { $text = $text.Substring(1) }   # 去掉 BOM，否则 XmlDocument 拒绝载入
    $texts[$rel] = $text

    if ($text.Contains("`r`n")) { Add-Error "[$rel] 含 CRLF 换行；本仓库统一使用 LF" }

    try {
        $doc = New-Object System.Xml.XmlDocument
        $doc.LoadXml($text)
    } catch {
        $msg = $_.Exception.Message
        if ($_.Exception.InnerException) { $msg = $_.Exception.InnerException.Message }
        if ($msg.Length -gt 160) { $msg = $msg.Substring(0, 160) + '...' }
        Add-Error ("[{0}] XML 不合法: {1}" -f $rel, $msg)
    }

    $lines = $text -split "`n"
    if ($lines.Count -gt 0 -and $lines[0] -match '<\?xml' -and $lines[0] -match '<ResourceDictionary') {
        Add-Error "[$rel] 文件头被压成一行：XML 声明与 <ResourceDictionary> 开标签合并了"
    }

    $seen = @{}
    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        $lineNo = $i + 1

        foreach ($m in [regex]::Matches($line, 'x:Key\s*=\s*"([^"]+)"')) {
            $k = $m.Groups[1].Value
            if (-not $keyDefs.ContainsKey($k)) { $keyDefs[$k] = @() }
            $keyDefs[$k] += ($rel + ':' + $lineNo)
            if ($seen.ContainsKey($k)) {
                Add-Error ("[{0}] 同文件重复定义 x:Key=""{1}""（第 {2} 行与第 {3} 行）" -f $rel, $k, $seen[$k], $lineNo)
            } else {
                $seen[$k] = $lineNo
            }
        }

        foreach ($m in [regex]::Matches($line, '\{(?:StaticResource|DynamicResource)\s+([^\s\},]+)')) {
            $k = $m.Groups[1].Value
            if ($k.StartsWith('{')) { continue }   # {x:Type ..} / {x:Static ..} 等类型型引用
            $refs.Add([pscustomobject]@{ Key = $k; File = $rel; Line = $lineNo })
        }
    }
}

# 引用悬空检查（按 key 聚合，避免刷屏）
$missing = @{}
foreach ($r in $refs) {
    if (-not $keyDefs.ContainsKey($r.Key)) {
        if (-not $missing.ContainsKey($r.Key)) { $missing[$r.Key] = New-Object System.Collections.Generic.List[string] }
        $missing[$r.Key].Add(($r.File + ':' + $r.Line))
    }
}
foreach ($k in ($missing.Keys | Sort-Object)) {
    $locs = $missing[$k]
    $head = ($locs | Select-Object -First 3) -join ', '
    Add-Error ("引用 {0} 共 {1} 处，但全仓库没有该 x:Key 定义：{2}" -f $k, $locs.Count, $head)
}

# 主题文件相对 HEAD 的批量误删探测（告警，不阻塞）
if (-not $SkipGitCheck -and (Get-Command git -ErrorAction SilentlyContinue)) {
    Push-Location -LiteralPath $RepoRoot
    try {
        foreach ($rel in ($texts.Keys | Where-Object { $_ -match '[\\/]Themes[\\/]' } | Sort-Object)) {
            $gitPath = $rel -replace '\\', '/'
            $headRaw = & git show ("HEAD:" + $gitPath) 2>$null
            if ($LASTEXITCODE -ne 0 -or -not $headRaw) { continue }
            $headText = ($headRaw -join "`n")
            $headCount = ([regex]::Matches($headText, 'x:Key\s*=\s*"')).Count
            $nowCount = ([regex]::Matches($texts[$rel], 'x:Key\s*=\s*"')).Count
            if ($headCount -gt 0 -and $nowCount -lt [math]::Floor($headCount * 0.7)) {
                Add-Warn ("[{0}] x:Key 数量从 HEAD 的 {1} 降到 {2}（减少超过 30%）；确认是有意精简而非批量误删" -f $rel, $headCount, $nowCount)
            }
        }
    } finally {
        Pop-Location
    }
}

Write-Host ''
Write-Host ("verify-themes: 扫描 {0} 个 XAML，定义 {1} 个 x:Key，解析 {2} 处资源引用" -f $files.Count, $keyDefs.Count, $refs.Count) -ForegroundColor Cyan

if ($script:warns.Count -gt 0) {
    Write-Host ''
    foreach ($w in $script:warns) { Write-Host ('WARN  ' + $w) -ForegroundColor Yellow }
}

if ($script:errors.Count -gt 0) {
    Write-Host ''
    foreach ($e in $script:errors) { Write-Host ('ERROR ' + $e) -ForegroundColor Red }
    Write-Host ''
    Write-Host ("校验失败：{0} 项错误" -f $script:errors.Count) -ForegroundColor Red
    exit 1
}

Write-Host ''
Write-Host '校验通过：无错误' -ForegroundColor Green
exit 0
