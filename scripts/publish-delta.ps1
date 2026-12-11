# 增量分发：把 out\release 与「基线」（上一版发布清单）比对，只把变化的文件打进增量包。
#
# 口径与 App 侧 UpdateApplier.PendingFiles 完全一致：按文件 sha256 比对，
# 本地哈希一致的文件既不进包也不覆盖；不做二进制差分包，也不做断点续传。
#
# 用法：
#   powershell -File scripts\publish-delta.ps1 -BaselineOnly   # 只记当前发布包的基线（发全量包时用）
#   powershell -File scripts\publish-delta.ps1                 # 相对基线出增量包
#   powershell -File scripts\publish-delta.ps1 -Base out\dist\基线.json
#   powershell -File scripts\publish-delta.ps1 -Base out\release   # 基线也可以直接给一个发布目录
#
# 产物：
#   out\dist\<版本>\清单.json                  更新清单（列出全部文件，App 只取变化的那几个）
#   out\dist\<版本>\app\… worker\… updater\…   只含变化的文件，路径相对发布根
#   out\dist\基线.json                        基线，每次跑完更新成这次的发布清单
#    （根下入口 APTool.exe 不参与增量更新：清单只记它的哈希 launcher 字段，入口变了要整包重发）
#
# 下发：把 <版本> 目录里的东西整体复制到 <安装根>\app\更新\，
#       再在设置页点「检查更新」→「下载并覆盖」。新装用户仍用 out\release 全量包。
param(
    [string]$Release = 'out\release',
    [string]$Out = 'out\dist',
    [string]$Version = '',
    [string]$Base = '',
    [string]$RootUrl = '',
    [switch]$BaselineOnly
)

$ErrorActionPreference = 'Continue'
$script:problems = 0

# 基线里的入口哈希（入口不进清单，只用来发现「入口变了」）
$script:baselineLauncher = ''
$repo = Split-Path -Parent $PSScriptRoot

function Fail([string]$message) {
    Write-Host "错误：$message" -ForegroundColor Red
    $script:problems++
}

function Resolve-Full([string]$path, [string]$fallback) {
    if ([string]::IsNullOrWhiteSpace($path)) { $path = $fallback }
    if ([System.IO.Path]::IsPathRooted($path)) { return $path }
    return [System.IO.Path]::GetFullPath((Join-Path $repo $path))
}

# 发布目录下全部文件：相对路径（正斜杠）、字节数、sha256（小写十六进制）。
function Get-ReleaseFiles([string]$root) {
    $list = New-Object System.Collections.ArrayList
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File -Force) {
        $relative = $file.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
        $sha = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        [void]$list.Add([pscustomobject]@{ Path = $relative; Size = $file.Length; Sha256 = $sha })
    }

    return @($list | Sort-Object -Property Path)
}

# 基线：可以是清单 JSON，也可以直接是一个发布目录。返回 小写路径 -> 文件 的字典。
function Get-Baseline([string]$path) {
    $map = @{}
    if ([string]::IsNullOrWhiteSpace($path)) { return $map }

    if (Test-Path -LiteralPath $path -PathType Container) {
        $launcherPath = Join-Path $path 'APTool.exe'
        if (Test-Path -LiteralPath $launcherPath -PathType Leaf) {
            $script:baselineLauncher = (Get-FileHash -LiteralPath $launcherPath -Algorithm SHA256).Hash.ToLowerInvariant()
        }

        foreach ($file in (Get-ReleaseFiles $path)) { $map[$file.Path.ToLowerInvariant()] = $file }
        Write-Host ("基线：发布目录 " + $path + "（" + $map.Count + " 个文件）")
        return $map
    }

    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        Write-Host ("基线：没有 " + $path + "，按首次发布处理（增量包等于全量）") -ForegroundColor Yellow
        return $map
    }

    try {
        $json = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    catch {
        Fail ("基线清单读不出来：" + $path + "：" + $_.Exception.Message)
        return $map
    }
    if ($null -ne $json.launcher -and -not [string]::IsNullOrWhiteSpace([string]$json.launcher.sha256)) {
        $script:baselineLauncher = [string]$json.launcher.sha256
    }


    foreach ($entry in $json.files) {
        $map[[string]$entry.path.ToLowerInvariant()] = [pscustomobject]@{
            Path = [string]$entry.path
            Size = [long]$entry.size
            Sha256 = [string]$entry.sha256
        }
    }

    Write-Host ("基线：清单 " + $path + "（" + $map.Count + " 个文件，版本 " + $json.version + "）")
    return $map
}

function Get-SizeText([long]$bytes) {
    if ($bytes -ge 1073741824) { return ("{0:N2} GB" -f ($bytes / 1073741824)) }
    return ("{0:N1} MB" -f ($bytes / 1048576))
}

$releaseDir = Resolve-Full $Release 'out\release'
$outDir = Resolve-Full $Out 'out\dist'
$basePath = Resolve-Full $Base ($Out + '\基线.json')
if ($Version -eq '') { $Version = Get-Date -Format 'yyyyMMdd-HHmmss' }

Write-Host "发布目录：$releaseDir"
Write-Host "输出目录：$outDir"
Write-Host "版本号　：$Version"

# 1. 发布目录布局门禁（与 publish-selfcontained.ps1 的产物规矩一致）
if (-not (Test-Path -LiteralPath $releaseDir -PathType Container)) {
    Fail "发布目录不存在，先跑 scripts\publish-selfcontained.ps1"
    Write-Host "失败：$($script:problems) 项" -ForegroundColor Red
    exit 1
}

$rootAllowed = @('APTool.exe', 'app', 'worker', 'updater')
foreach ($entry in Get-ChildItem -LiteralPath $releaseDir -Force) {
    if ($rootAllowed -notcontains $entry.Name) { Fail ("发布根下多出 " + $entry.Name + "，发布布局不对") }
}

foreach ($folder in @('app', 'worker', 'updater')) {
    if (-not (Test-Path -LiteralPath (Join-Path $releaseDir $folder) -PathType Container)) {
        Fail ("发布根下缺少 " + $folder + "\")
    }
}

if ($script:problems -gt 0) {
    Write-Host "失败：$($script:problems) 项" -ForegroundColor Red
    exit 1
}

# 2. 全量哈希：清单列出全部文件，App 靠它判断「本地一致就跳过」
Write-Host "[1/4] 计算发布包哈希…"
$current = Get-ReleaseFiles $releaseDir
if ($current.Count -eq 0) {
    Fail '发布目录里没有文件'
    Write-Host "失败：$($script:problems) 项" -ForegroundColor Red
    exit 1
}

# 根下入口 APTool.exe 不参与增量更新（README「发布目录」）：它留在清单之外，
# 只把 size/sha256 记进 launcher 字段，好发现「入口变了」时需要整包重发。
$totalBytes = 0
foreach ($file in $current) { $totalBytes += $file.Size }

$launcher = @($current | Where-Object { $_.Path -eq 'APTool.exe' })
$current = @($current | Where-Object { $_.Path -ne 'APTool.exe' })
$launcherSize = 0
$launcherSha = ''
if ($launcher.Count -eq 1) {
    $launcherSize = $launcher[0].Size
    $launcherSha = $launcher[0].Sha256
}
else {
    Fail '发布根下缺少入口 APTool.exe，发布布局不对'
}

if ($current.Count -gt 5000) { Fail ("文件数 " + $current.Count + " 超过清单上限 5000") }
foreach ($file in $current) {
    if ($file.Path.Length -gt 200) { Fail ("路径太长：" + $file.Path) }
    if ($file.Sha256 -notmatch '^[0-9a-f]{64}$') { Fail ("校验值不是 64 位十六进制：" + $file.Path) }
}

Write-Host ("      文件 " + $current.Count + " 个（另有根下入口 " + (Get-SizeText $launcherSize) + " 不进增量），合计 " + (Get-SizeText $totalBytes))

# 3. 与基线比对：哈希变了或基线里没有的才进增量包
Write-Host "[2/4] 与基线比对…"
$baseline = Get-Baseline $basePath
if ($script:baselineLauncher -ne '' -and $launcherSha -ne '' -and $script:baselineLauncher -ne $launcherSha) {
    Write-Host '注意：入口 APTool.exe 与基线不同。入口不参与增量更新，这次要连入口一起发全量包。' -ForegroundColor Yellow
}

$changed = New-Object System.Collections.ArrayList
$replaced = 0
$added = 0
foreach ($file in $current) {
    $key = $file.Path.ToLowerInvariant()
    if ($baseline.ContainsKey($key) -and $baseline[$key].Sha256 -eq $file.Sha256) { continue }
    [void]$changed.Add($file)
    if ($baseline.ContainsKey($key)) { $replaced++ } else { $added++ }
}

$changedBytes = 0
foreach ($file in $changed) { $changedBytes += $file.Size }
Write-Host ("      变化 " + $changed.Count + " 个（覆盖 " + $replaced + " / 新增 " + $added + "），" + (Get-SizeText $changedBytes))

# 4. 落盘：清单 + 变化的文件
$packageDir = Join-Path $outDir $Version
$baselineFile = Join-Path $outDir '基线.json'
$manifestText = New-Object System.Text.StringBuilder
[void]$manifestText.AppendLine('{')
[void]$manifestText.AppendLine('  "schema": 1,')
[void]$manifestText.AppendLine('  "version": "' + $Version + '",')
if ($RootUrl -ne '') {
    [void]$manifestText.AppendLine('  "rootUrl": "' + $RootUrl.Replace('\', '/') + '",')
}

[void]$manifestText.AppendLine('  "launcher": { "size": ' + $launcherSize + ', "sha256": "' + $launcherSha + '" },')
[void]$manifestText.AppendLine('  "files": [')
for ($i = 0; $i -lt $current.Count; $i++) {
    $file = $current[$i]
    $comma = if ($i -lt $current.Count - 1) { ',' } else { '' }
    [void]$manifestText.AppendLine('    { "path": "' + $file.Path + '", "size": ' + $file.Size + ', "sha256": "' + $file.Sha256 + '" }' + $comma)
}

[void]$manifestText.AppendLine('  ]')
[void]$manifestText.Append('}')
$manifestJson = $manifestText.ToString()
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if (-not (Test-Path -LiteralPath $outDir -PathType Container)) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

try {
    [System.IO.File]::WriteAllText($baselineFile, $manifestJson, $utf8NoBom)
}
catch {
    Fail ("基线写不出来：" + $baselineFile + "：" + $_.Exception.Message)
}

if ($BaselineOnly) {
    Write-Host "[3/4] 只记基线（-BaselineOnly），不打包"
    Write-Host "[4/4] 基线已写：$baselineFile"
    if ($script:problems -gt 0) {
        Write-Host "失败：$($script:problems) 项" -ForegroundColor Red
        exit 1
    }

    Write-Host '完成：基线已记录，下次跑本脚本即出增量包' -ForegroundColor Green
    exit 0
}

Write-Host "[3/4] 打增量包 → $packageDir"
if (Test-Path -LiteralPath $packageDir) {
    Remove-Item -LiteralPath $packageDir -Recurse -Force
}

New-Item -ItemType Directory -Path $packageDir -Force | Out-Null
$written = 0
foreach ($file in $changed) {
    $dest = Join-Path $packageDir ($file.Path.Replace('/', '\'))
    $folder = [System.IO.Path]::GetDirectoryName($dest)
    if (-not (Test-Path -LiteralPath $folder -PathType Container)) {
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
    }

    Copy-Item -LiteralPath (Join-Path $releaseDir ($file.Path.Replace('/', '\'))) -Destination $dest -Force
    $written++
}

$manifestPath = Join-Path $packageDir '清单.json'
[System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)

# 5. 自校验：基线 + 增量包必须能还原成这次的发布清单，且包里不能夹带没变化的文件
Write-Host "[4/4] 校验增量包…"
foreach ($file in $current) {
    $staged = Join-Path $packageDir ($file.Path.Replace('/', '\'))
    $key = $file.Path.ToLowerInvariant()
    $inBaseline = $baseline.ContainsKey($key) -and $baseline[$key].Sha256 -eq $file.Sha256
    if ($inBaseline) {
        if (Test-Path -LiteralPath $staged -PathType Leaf) {
            Fail ("包里带了没变化的文件：" + $file.Path)
        }

        continue
    }

    if (-not (Test-Path -LiteralPath $staged -PathType Leaf)) {
        Fail ("包里缺少变化的文件：" + $file.Path)
        continue
    }

    $stagedSha = (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($stagedSha -ne $file.Sha256) { Fail ("包里文件与清单不符：" + $file.Path) }
    if ((Get-Item -LiteralPath $staged).Length -ne $file.Size) { Fail ("包里文件大小与清单不符：" + $file.Path) }
}

if (Test-Path -LiteralPath (Join-Path $packageDir 'APTool.exe') -PathType Leaf) {
    Fail '增量包里不该有入口 APTool.exe：入口不参与增量更新'
}

$packageFiles = @(Get-ChildItem -LiteralPath $packageDir -Recurse -File -Force)
if ($packageFiles.Count -ne ($changed.Count + 1)) {
    Fail ("包内文件数不对：包里 " + $packageFiles.Count + " 个，应当是变化 " + $changed.Count + " 个加清单 1 个")
}

foreach ($entry in $packageFiles) {
    $relative = $entry.FullName.Substring($packageDir.Length).TrimStart('\', '/').Replace('\', '/')
    if ($relative -eq '清单.json') { continue }
    if (-not ($changed | Where-Object { $_.Path -eq $relative })) {
        Fail ("包里有清单之外的文件：" + $relative)
    }
}

try {
    $parsed = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($parsed.schema -ne 1) { Fail '清单 schema 不是 1' }
    if ([string]$parsed.version -ne $Version) { Fail '清单版本号与本次版本不一致' }
    if (@($parsed.files).Count -ne $current.Count) { Fail '清单文件数与发布包不一致' }
}
catch {
    Fail ("清单读不回来：" + $_.Exception.Message)
}

$packageBytes = 0
foreach ($entry in $packageFiles) { $packageBytes += $entry.Length }

Write-Host ''
Write-Host ("增量包：" + $packageDir)
Write-Host ("          文件 " + $changed.Count + " 个（覆盖 " + $replaced + " / 新增 " + $added + "），" + (Get-SizeText $packageBytes) + "；全量 " + (Get-SizeText ($totalBytes + 4096)))
Write-Host ("          清单列出全部 " + $current.Count + " 个文件（根下入口 APTool.exe 不进清单），App 只取其中变化的那几个")
Write-Host ("基线已更新：" + $baselineFile)
Write-Host ("下发：把 " + $Version + " 目录里的东西整体复制到 <安装根>\app\更新\ 后，在设置页点「检查更新」→「下载并覆盖」")

if ($script:problems -gt 0) {
    Write-Host "失败：$($script:problems) 项" -ForegroundColor Red
    exit 1
}

Write-Host '完成：增量包校验通过' -ForegroundColor Green
exit 0
