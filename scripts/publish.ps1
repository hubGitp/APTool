<#
.SYNOPSIS
    发布 XingYuan.App + XingYuan.Worker 为 win-x64 自包含目录。

.DESCRIPTION
    App 与 Worker 都以 win-x64 自包含发布，Worker 输出复制到 <Output>\worker\，
    保证发布目录在没有 .NET 运行时的干净机器上也能启动。

    地图与定位器资产默认从仓库 assets\ 打包：
      assets\locator -> <Output>\locator
      assets\maps    -> <Output>\maps
      assets\python  -> <Output>\python   （由 scripts\prepare-locator.ps1 生成）
    三者缺一即失败：发布版不允许出现"能启动但永远未定位"的半包。

    缺少关键文件（XingYuan.App.exe、worker\XingYuan.Worker.exe、自包含运行时文件、
    定位器脚本、地图元数据与底图、内置 python）时退出码非 0。
#>
param(
    [string]$Output = '',
    [string]$Configuration = 'Release',
    [string]$LocatorDir = '',
    [string]$MapsDir = '',
    [string]$PythonHome = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

$dotnetCommand = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($null -ne $dotnetCommand) {
    $dotnet = $dotnetCommand.Source
} elseif (Test-Path -LiteralPath 'C:\Program Files\dotnet\dotnet.exe' -PathType Leaf) {
    $dotnet = 'C:\Program Files\dotnet\dotnet.exe'
} else {
    throw 'dotnet was not found on PATH or at C:\Program Files\dotnet\dotnet.exe.'
}
Write-Host "Using dotnet: $dotnet"

if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $root 'artifacts\publish'
}
$Output = [System.IO.Path]::GetFullPath($Output)
$workerStaging = Join-Path $root 'artifacts\publish-worker-staging'

function Invoke-Publish {
    param([string]$Project, [string]$OutDir)
    if (Test-Path -LiteralPath $OutDir) {
        Remove-Item -LiteralPath $OutDir -Recurse -Force
    }
    Write-Host "Publishing $Project -> $OutDir"
    & $dotnet publish $Project -c $Configuration -r win-x64 --self-contained true `
        -p:PublishSingleFile=false -p:DebugType=none -o $OutDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Project (exit $LASTEXITCODE)" }
}

Invoke-Publish '.\src\XingYuan.App\XingYuan.App.csproj' $Output
Invoke-Publish '.\src\XingYuan.Worker\XingYuan.Worker.csproj' $workerStaging

# Worker 复制到 publish\worker\（App 的 WorkerResolver 第一优先级就是 App 目录下 worker\）。
$workerDir = Join-Path $Output 'worker'
if (Test-Path -LiteralPath $workerDir) { Remove-Item -LiteralPath $workerDir -Recurse -Force }
New-Item -ItemType Directory -Path $workerDir -Force | Out-Null
Copy-Item -Path (Join-Path $workerStaging '*') -Destination $workerDir -Recurse -Force
Remove-Item -LiteralPath $workerStaging -Recurse -Force

# 地图 / 定位器 / 内置 Python：默认取仓库 assets\，可用参数覆盖。缺一即失败，不生成半包。
$assetsRoot = Join-Path $root 'assets'
if ([string]::IsNullOrWhiteSpace($LocatorDir)) { $LocatorDir = Join-Path $assetsRoot 'locator' }
if ([string]::IsNullOrWhiteSpace($MapsDir)) { $MapsDir = Join-Path $assetsRoot 'maps' }
if ([string]::IsNullOrWhiteSpace($PythonHome)) { $PythonHome = Join-Path $assetsRoot 'python' }

if (-not (Test-Path -LiteralPath $LocatorDir -PathType Container)) {
    throw "LocatorDir not found: $LocatorDir"
}
$locatorTarget = Join-Path $Output 'locator'
if (Test-Path -LiteralPath $locatorTarget) { Remove-Item -LiteralPath $locatorTarget -Recurse -Force }
Copy-Item -LiteralPath $LocatorDir -Destination $locatorTarget -Recurse -Force
Write-Host "Copied locator assets from $LocatorDir"

if (-not (Test-Path -LiteralPath $MapsDir -PathType Container)) {
    throw "MapsDir not found: $MapsDir"
}
$mapsTarget = Join-Path $Output 'maps'
if (Test-Path -LiteralPath $mapsTarget) { Remove-Item -LiteralPath $mapsTarget -Recurse -Force }
Copy-Item -LiteralPath $MapsDir -Destination $mapsTarget -Recurse -Force
Write-Host "Copied map assets from $MapsDir"

$pythonExe = Join-Path $PythonHome 'python.exe'
if (-not (Test-Path -LiteralPath $pythonExe -PathType Leaf)) {
    throw "PythonHome does not contain python.exe: $PythonHome（先运行 scripts\prepare-locator.ps1）"
}
$pythonTarget = Join-Path $Output 'python'
if (Test-Path -LiteralPath $pythonTarget) { Remove-Item -LiteralPath $pythonTarget -Recurse -Force }
Copy-Item -LiteralPath $PythonHome -Destination $pythonTarget -Recurse -Force
Write-Host "Copied python runtime from $PythonHome"

# ---- 关键文件校验：缺一即失败，并给出具体路径 ----
$required = @(
    (Join-Path $Output 'XingYuan.App.exe'),
    (Join-Path $Output 'XingYuan.App.dll'),
    (Join-Path $Output 'XingYuan.App.runtimeconfig.json'),
    (Join-Path $Output 'XingYuan.Core.dll'),
    (Join-Path $Output 'coreclr.dll'),
    (Join-Path $Output 'hostfxr.dll'),
    (Join-Path $Output 'hostpolicy.dll'),
    (Join-Path $Output 'worker\XingYuan.Worker.exe'),
    (Join-Path $Output 'worker\XingYuan.Worker.dll'),
    (Join-Path $Output 'worker\XingYuan.Worker.runtimeconfig.json'),
    (Join-Path $Output 'worker\coreclr.dll'),
    (Join-Path $Output 'locator\navpos3.py'),
    (Join-Path $Output 'maps\meta.json'),
    (Join-Path $Output 'maps\routes.json'),
    (Join-Path $Output 'python\python.exe')
)

# 地图元数据里声明的整图必须都在包里（第一阶段地图页用的是 match 全图）
$mapMetaPath = Join-Path $Output 'maps\meta.json'
$mapEntries = @()
if (Test-Path -LiteralPath $mapMetaPath -PathType Leaf) {
    $mapMeta = Get-Content -LiteralPath $mapMetaPath -Raw | ConvertFrom-Json
    foreach ($prop in ($mapMeta.PSObject.Properties | Sort-Object Name)) {
        $entry = $prop.Value
        $rel = $entry.match.file
        if ([string]::IsNullOrWhiteSpace($rel)) { $rel = $entry.file }
        $required += (Join-Path $Output ('maps\' + ($rel -replace '/', '\')))
        $mapEntries += [ordered]@{
            key  = $prop.Name
            name = $entry.name
            size = $entry.size
            file = $rel
            hash = $entry.match.hash
        }
    }
}

$missing = @($required | Where-Object { -not (Test-Path -LiteralPath $_ -PathType Leaf) })
if ($missing.Count -gt 0) {
    Write-Host 'Publish verification FAILED. Missing required files:' -ForegroundColor Red
    foreach ($m in $missing) { Write-Host "  $m" -ForegroundColor Red }
    exit 2
}

$appVersion = '0.0.0'
try {
    $versionInfo = (Get-Item -LiteralPath (Join-Path $Output 'XingYuan.App.exe')).VersionInfo
    if (-not [string]::IsNullOrWhiteSpace($versionInfo.ProductVersion)) { $appVersion = $versionInfo.ProductVersion }
} catch { }

$mapMetaHash = ''
try {
    $mapMetaHash = (Get-FileHash -LiteralPath (Join-Path $Output 'maps\meta.json') -Algorithm SHA256).Hash
} catch { }

$manifest = [ordered]@{
    schema        = 1
    createdUtc    = (Get-Date).ToUniversalTime().ToString('o')
    configuration = $Configuration
    runtime       = 'win-x64'
    selfContained = $true
    appVersion    = $appVersion
    entryPoint    = 'XingYuan.App.exe'
    worker        = 'worker/XingYuan.Worker.exe'
    locator       = 'locator'
    python        = 'python'
    mapIntegrated = $true
    maps          = [ordered]@{
        count     = $mapEntries.Count
        metaSha256 = $mapMetaHash
        entries   = $mapEntries
    }
    notes         = 'Read-only map page + on-demand locator are integrated; locator writes only to %LOCALAPPDATA%\XingYuan\locator.'
}
$manifestPath = Join-Path $Output 'publish-manifest.json'
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

Write-Host "Publish OK: $Output"
Write-Host "Manifest: $manifestPath"
exit 0
