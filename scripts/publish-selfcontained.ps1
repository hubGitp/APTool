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
    Write-Host "[1/4] publish Worker (self-contained, R2R)"
    dotnet publish "src\XingYuan.Worker\XingYuan.Worker.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o "$Out\worker" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Worker publish failed" }

    Write-Host "[2/4] publish App (self-contained, R2R)"
    dotnet publish "src\XingYuan.App\XingYuan.App.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o $Out | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "App publish failed" }

    # 独立更新器：App 不能覆盖自己的文件，退出后也没法继续干活，覆盖交给它。
    # 单文件自包含（不打散成一目录）：App 会把它整包复制到临时目录再运行，文件越少越不容易漏。
    Write-Host "[3/4] publish Updater (self-contained, single file)"
    dotnet publish "src\XingYuan.Updater\XingYuan.Updater.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$Out\updater" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Updater publish failed" }

    Write-Host "[4/4] 校验产物"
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
        "$Out\\worker\\data\\map\\manifest.json",
        # 独立更新器：设置页的「下载并覆盖」靠它，缺了就只能拒绝更新（不再退回 App 自己覆盖自己）。
        "$Out\\updater\\XingYuan.Updater.exe"
    )
    foreach ($path in $checks) {
        if (-not (Test-Path $path)) { throw "产物缺失：$path" }
    }
    # 地图包正向校验（文档 §5.3 第 7 条 / §9）：包里不能只有 manifest，产物也必须在，哈希、地图标识、
    # 点位与有限高度都得对得上发行输入清单。路径规则不在这里抄一份：--map-base 指发布根，目录由 Core 的
    # MapRoots 解析（界面、传送与诊断同一套），问题清单也由 Core 生成。
    $mapRoot = Resolve-Path $Out
    $releaseInputs = "data\map\release-inputs.json"
    if (-not (Test-Path $releaseInputs)) { throw "缺发行输入清单：$releaseInputs" }
    dotnet run --project "tests\XingYuan.Tests.Smoke\XingYuan.Tests.Smoke.csproj" -c $Configuration -v quiet -- `
        --map-verify --map-base "$mapRoot" --release-inputs $releaseInputs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "地图包校验未通过：清单哈希或发行输入不一致（见上面的问题清单）" }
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
    Write-Host "地图包校验通过：发行输入清单里的每张图哈希、标识、点位与高度都一致"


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

