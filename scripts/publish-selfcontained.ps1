# 发布脚本：一次产出可分发目录 out\app（自包含 + R2R，目标机无需装 .NET）。
# 用法： pwsh scripts\publish-selfcontained.ps1            # Release, win-x64
#        pwsh scripts\publish-selfcontained.ps1 -Out out\app-debug -Configuration Debug
#
# 自测任务（demo.actions / capture.smoke / capture.longrun）由 Worker 的 --selftest 开关控制，默认**开着**：
# 8 个 IPC 集成场景与 App 的「冒烟」按钮都依赖它们。发布包若不想携带「绕过前台守门、真发鼠标点击」的
# demo.actions，就必须让 App 拉起 Worker 时带上 `--selftest off`——注意这样做之后 App 的「冒烟」按钮会收到
# unknown-task。这是个需要先给 App 换一个常驻任务（如 capture.probe）才能关的取舍，本轮只登记、不改默认。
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
        "$Out\worker\XingYuan.Core.dll",
        # WGC 主路径的硬依赖：WinRT 投影运行时 + D3D11/DXGI 封装。缺任何一个，包在目标机上会
        # “能启动、一开采集就 capture-failed”，所以发布即校验，不留到用户机器上才发现。
        "$Out\worker\Microsoft.Windows.SDK.NET.dll",
        "$Out\worker\WinRT.Runtime.dll",
        "$Out\worker\Vortice.Direct3D11.dll",
        "$Out\worker\Vortice.DXGI.dll"
    )
    foreach ($path in $checks) {
        if (-not (Test-Path $path)) { throw "产物缺失：$path" }
    }

    # 自包含校验：runtimeconfig.json 里不能出现 framework 依赖（出现就说明还是框架依赖发布）
    $runtimeConfig = Get-ChildItem $Out -Filter "XingYuan.App.runtimeconfig.json" | Select-Object -First 1
    $workerConfig = Get-ChildItem "$Out\worker" -Filter "XingYuan.Worker.runtimeconfig.json" | Select-Object -First 1
    if (-not $workerConfig) { throw "缺少 Worker 的 runtimeconfig，worker 无法独立启动" }
    foreach ($cfg in @($runtimeConfig, $workerConfig)) {
        if (-not $cfg) { throw "缺少 runtimeconfig：$($cfg.Name)" }
        $json = Get-Content $cfg.FullName -Raw | ConvertFrom-Json
        if ($json.runtimeOptions.frameworks) {
            throw "仍是框架依赖发布（$($cfg.Name) 含 frameworks），目标机没装 .NET 10 会启动失败"
        }
    }

    $size = (Get-ChildItem $Out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ("完成：{0}  合计 {1:N1} MB" -f (Resolve-Path $Out), $size)
}
finally {
    Pop-Location
}

