# 发布脚本：一次产出可分发目录 out\app（自包含 + R2R，目标机无需装 .NET）。
# 用法： pwsh scripts\publish-selfcontained.ps1            # Release, win-x64
#        pwsh scripts\publish-selfcontained.ps1 -Out out\app-debug -Configuration Debug
#
# 任务注册：`capture.smoke` 常驻注册（产品功能，只验帧、不发输入）；`capture.longrun` / `demo.actions` 只在 `--selftest` 开启时注册。
# App 拉起 Worker 已带 `--selftest off`，所以发布包不含会真发鼠标事件的 `demo.actions`，而「冒烟」按钮（只发 `capture.smoke`）仍可用。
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
        # 1-9：SQLite 原生库。缺了它 Worker 一写台账就崩，是自包含发布里最容易漏的资产。
        "$Out\worker\e_sqlite3.dll",
        "$Out\\worker\\Vortice.DXGI.dll",
        # 场景锚点：识别能力的唯一输入。缺了不会崩，但“看得见却认不出”，
        # 而这类缺失在开发机上永远发现不了（开发机输出目录里有）。发布即校验。
        # 场景锚点与拾取模板：识别能力的唯一输入。缺了不会崩，但“看得见却认不出/不会点”，
        # 而这类缺失在开发机上永远发现不了（开发机输出目录里有）。发布即校验。
        "$Out\\worker\\anchors.json",
        "$Out\\worker\\anchors.json",
        "$Out\\worker\\interact.json",
        # 传送全流程（1-7）的两份输入：模板白名单 + 地图包。缺模板 → teleport-templates-missing，
        # 缺包 → map-package-missing，都是 fail-closed，所以发布就得拦住，不能等到真机上看任务失败。
        "$Out\\worker\\teleport.json",
        "$Out\\worker\\data\\map\\manifest.json"
    )
    foreach ($path in $checks) {
        if (-not (Test-Path $path)) { throw "产物缺失：$path" }
    }
    # 地图包正向校验（文档 §5.3 第 7 条 / §9）：包里不能只有 manifest，产物也必须在，且
    # 逐个文件重算 sha256 —— manifest 是 Worker 做 map-package-drift 的判据，它要是骗人，
    # 传送任务就会在“数据没变”的假前提下拿错坐标。两处都不许静默通过。
    $mapRoot = Join-Path $Out "worker\data\map"
    $mapManifest = Get-Content (Join-Path $mapRoot "manifest.json") -Raw | ConvertFrom-Json
    $mapCount = 0
    foreach ($map in $mapManifest.maps) {
        $file = Join-Path $mapRoot $map.file
        if (-not (Test-Path $file)) { throw "地图产物缺失：$file" }
        $actual = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $map.sha256) { throw "地图产物哈希与 manifest 不符：$file（manifest=$($map.sha256)，实际=$actual）" }
        if (-not $map.sources) { throw "manifest 缺少来源声明（sources）：$file" }
        $mapCount++
    }
    if ($mapCount -eq 0) { throw "manifest.json 里一个地图都没有：地图包是空的" }
    $workerRoot = Join-Path (Resolve-Path $Out) "worker"
    $locatorConfig = Join-Path $workerRoot "locator-calibration.json"
    if (Test-Path -LiteralPath $locatorConfig) {
        $calibration = Get-Content -LiteralPath $locatorConfig -Raw | ConvertFrom-Json
        $relativeBasemap = [string]$calibration.basemap.file
        if ([string]::IsNullOrWhiteSpace($relativeBasemap) -or [IO.Path]::IsPathRooted($relativeBasemap)) {
            throw "定位器底图必须使用包内相对路径"
        }
        $basemap = [IO.Path]::GetFullPath((Join-Path $workerRoot $relativeBasemap))
        if (-not $basemap.StartsWith($workerRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw "定位器底图路径超出 Worker 目录"
        }
        $expectedSize = [long]$calibration.basemap.width * [long]$calibration.basemap.height
        if ($expectedSize -le 0 -or $expectedSize -gt 64MB -or (Get-Item -LiteralPath $basemap).Length -ne $expectedSize) {
            throw "定位器底图尺寸不符：$basemap"
        }
        if ((Get-FileHash -LiteralPath $basemap -Algorithm SHA256).Hash -ne $calibration.basemap.sha256) {
            throw "定位器底图哈希不符：$basemap"
        }
    } else {
        Write-Host "定位未启用：当前没有可发布的真机标定与底图"
    }
    Write-Host "地图包校验通过：$mapCount 个地图，产物 sha256 与 manifest 一致"


    # 反向门禁：只有 Worker 碰库（WAL 单写者）。App 通过 Core 的传递引用会把整个存储栈打进来，
    # 一旦有人在 App 侧 new 一个 SqliteRunStore，就成了双写者——不会立刻炸，只在 checkpoint /
    # 独占锁上偶发 SQLITE_BUSY。App 从不 open 库，所以这里直接剥掉原生库并断言它不存在：
    # 缺少原生库时任何“App 侧开库”都会立刻 DllNotFound（吵，但看得见），不会悄悄变成第二个写者。
    #
    # 递归扫而只看根目录：开发态的输出里还有 runtimes\win-*\native\e_sqlite3.dll 这种副本，
    # 只清根目录会漏掉它们，发布包里就还留着一条能开库的路。
    # 注意排除 worker\：Worker 必须留着它（它就是唯一的写者）。
    $workerDir = Join-Path (Resolve-Path $Out) "worker"
    $straySqlite = Get-ChildItem $Out -Recurse -Filter "e_sqlite3.dll" -File |
        Where-Object { -not $_.FullName.StartsWith($workerDir, [StringComparison]::OrdinalIgnoreCase) }
    if ($straySqlite) {
        $straySqlite | Remove-Item -Force
        Write-Host "清理：App 侧 $($straySqlite.Count) 份 e_sqlite3.dll 已移除（只有 Worker 允许持有台账连接）"
    }
    $left = Get-ChildItem $Out -Recurse -Filter "e_sqlite3.dll" -File |
        Where-Object { -not $_.FullName.StartsWith($workerDir, [StringComparison]::OrdinalIgnoreCase) }
    if ($left) {
        throw "App 侧仍含 e_sqlite3.dll（$(($left | ForEach-Object FullName) -join ', ')）：只有 Worker 允许持有台账连接"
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

