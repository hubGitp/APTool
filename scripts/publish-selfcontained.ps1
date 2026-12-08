# 发布脚本：一次产出可分发目录 out\app（自包含 + R2R，目标机无需装 .NET）。
# 用法： pwsh scripts\publish-selfcontained.ps1            # Release, win-x64
#        pwsh scripts\publish-selfcontained.ps1 -Out out\app-debug -Configuration Debug
param(
    [string]$Out = "out\app",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
    New-Item -ItemType Directory -Path $Out -Force | Out-Null

    # Worker 单独发布到 worker\ 子目录：自包含，App 崩溃/被杀也能独立存活一小会儿（由 Job Object 收尾）。
    # 不能和 App 同目录，否则两份 runtime（coreclr/hostfxr）会互相覆盖。
    Write-Host "[1/3] publish Worker (self-contained, R2R)"
    dotnet publish "src\XingYuan.Worker\XingYuan.Worker.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o "$Out\worker" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Worker publish failed" }

    Write-Host "[2/3] publish App (self-contained, R2R)"
    dotnet publish "src\XingYuan.App\XingYuan.App.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o $Out | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "App publish failed" }

    Write-Host "[3/3] 校验产物"
    $checks = @(
        "$Out\XingYuan.App.exe",
        "$Out\worker\XingYuan.Worker.exe",
        "$Out\worker\XingYuan.Core.dll"
    )
    foreach ($path in $checks) {
        if (-not (Test-Path $path)) { throw "产物缺失：$path" }
    }

    # 自包含校验：runtimeconfig.json 里不能出现 framework 依赖（出现就说明还是框架依赖发布）
    $runtimeConfig = Get-ChildItem $Out -Filter "XingYuan.App.runtimeconfig.json" | Select-Object -First 1
    if ($runtimeConfig) {
        $json = Get-Content $runtimeConfig.FullName -Raw | ConvertFrom-Json
        if ($json.runtimeOptions.frameworks) {
            throw "仍是框架依赖发布（runtimeconfig 含 frameworks），目标机没装 .NET 10 会启动失败"
        }
    }

    $size = (Get-ChildItem $Out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ("完成：{0}  合计 {1:N1} MB" -f (Resolve-Path $Out), $size)
}
finally {
    Pop-Location
}

