# Regenerate the default map data set (packages + tiles + icons + display layers)
# from an external map folder, then verify it.
#
# The external folder is NOT part of this repository (third-party / game art).
# It is only read locally; everything it produces lands in -Out, which is also
# gitignored. Builds and publishes carry -Out into the app output folder, so a
# packaged app starts with maps already available.
#
# 外部数据目录一律按「相对本仓库」书写（仓库同级目录），脚本运行时先 Set-Location 到仓库根，
# 所以下面的默认值落到 <仓库上级>\星原地图助手\...，不写机器绝对路径。
# 默认值含中文：本文件必须存成 UTF-8 with BOM，否则 PowerShell 5.1 按 ANSI 读成乱码。
[CmdletBinding()]
param(
    [string]$Source = '..\星原地图助手\maps',
    [string]$Out = 'data\map\import',
    [string]$Site = '..\星原地图助手\sync\mapdata.json',
    [string]$Only = '',
    [switch]$NoTiles,
    [switch]$NoBuild
)

# Native commands write progress to stderr; 'Stop' would turn that into a
# terminating error, so failures are judged by exit codes instead.
$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

if (-not (Test-Path -LiteralPath $Source)) {
    Write-Error ("source folder not found: " + $Source)
    exit 2
}

$outFull = [IO.Path]::GetFullPath((Join-Path $repo $Out))
$sourceFull = (Resolve-Path -LiteralPath $Source).Path
Write-Output ("source: " + $sourceFull)
Write-Output ("output: " + $outFull)

$project = Join-Path $repo 'tests\XingYuan.Tests.Smoke'
$common = @('run', '-c', 'Release', '--project', $project, '--')
if ($NoBuild) { $common = @('run', '-c', 'Release', '--project', $project, '--no-build', '--') }

$convert = $common + @('--map-convert', '--src', $sourceFull, '--out', $outFull)
if ($Only) { $convert += @('--only', $Only) }
if ($NoTiles) { $convert += @('--no-tiles') }

# Heights (wy) only exist in the site snapshot; without it every point stays
# 'height unknown'. A missing snapshot is a skip, not a failure.
if ($Site -and (Test-Path -LiteralPath $Site)) {
    $siteFull = (Resolve-Path -LiteralPath $Site).Path
    $convert += @('--site', $siteFull)
    Write-Output ("heights: " + $siteFull)
}
else {
    Write-Output ("site snapshot missing, heights stay empty: " + $Site)
}

& dotnet @convert
if ($LASTEXITCODE -ne 0) {
    Write-Error ("convert failed with exit code " + $LASTEXITCODE)
    exit $LASTEXITCODE
}

$verify = $common + @('--map-verify', '--map-out', $outFull)
& dotnet @verify
if ($LASTEXITCODE -ne 0) {
    Write-Error ("verify failed with exit code " + $LASTEXITCODE)
    exit $LASTEXITCODE
}

$iconDir = Join-Path $outFull 'icons'
$iconCount = 0
if (Test-Path -LiteralPath $iconDir) {
    $iconCount = @(Get-ChildItem -LiteralPath $iconDir -File -Filter *.png).Count
}

$packageCount = @(Get-ChildItem -LiteralPath $outFull -File -Filter *.json |
    Where-Object { $_.Name -ne 'manifest.json' }).Count
Write-Output ("done: " + $packageCount + " packages, " + $iconCount + " icons")
Write-Output "rebuild the app to copy this data into its output folder."
exit 0
