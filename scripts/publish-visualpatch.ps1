# 独立视觉补丁工具发布脚本：产出 out\visualpatch（单文件 + 自包含，目标机无需装 .NET）。
# 用法： powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-visualpatch.ps1
#        powershell -NoProfile -ExecutionPolicy Bypass -File scripts\publish-visualpatch.ps1 -Out $env:TEMP\vp-test
#
# 与 publish-selfcontained.ps1 分开：那个脚本发的是 App + Worker + Updater（含地图包与发行输入清单校验），
# 而这个工具要在“游戏和主程序都没跑”的机器上单独发、单独跑，两边互不依赖、互不拖累。
param(
    [string]$Out = "out\visualpatch"
)

# 本机是 PowerShell 5.1：不用 ??、三元这些 PS7 语法；成功与否只看 $LASTEXITCODE。
# 用 Continue 而不是 Stop：dotnet 的退出码要自己判，Stop 会把它变成异常，反而丢掉了真实码。
$ErrorActionPreference = 'Continue'

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $dotnet) {
        Write-Host "找不到 dotnet：发布机需要 .NET SDK 10（目标机不需要）"
        exit 1
    }

    if (Test-Path -LiteralPath $Out) {
        Remove-Item -LiteralPath $Out -Recurse -Force
    }
    New-Item -ItemType Directory -Path $Out -Force | Out-Null

    Write-Host "[1/2] publish XingYuan.VisualPatch (self-contained, single file)"
    dotnet publish "src\XingYuan.VisualPatch\XingYuan.VisualPatch.csproj" -c Release -r win-x64 `
        --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none -o $Out | Out-Host
    if ($LASTEXITCODE -ne 0) {
        Write-Host "发布失败：dotnet publish 退出码 $LASTEXITCODE"
        exit 1
    }

    Write-Host "[2/2] 校验产物"
    $exe = Join-Path $Out "XingYuan.VisualPatch.exe"
    if (-not (Test-Path -LiteralPath $exe)) {
        Write-Host "产物缺失：$exe（单文件发布没产出 exe，说明发布参数或运行时标识不对）"
        exit 1
    }

    $sizeMb = [math]::Round((Get-Item -LiteralPath $exe).Length / 1MB, 1)
    Write-Host ("完成：{0}（{1} MB）" -f (Resolve-Path -LiteralPath $exe).Path, $sizeMb)
}
finally {
    Pop-Location
}
