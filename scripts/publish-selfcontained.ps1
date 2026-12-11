# 发布脚本：一次产出可分发目录 out\release（自包含 + R2R，目标机无需装 .NET）。
# 产出布局照「星原地图助手 发布版」的规矩：根目录只有一个入口 exe + 三个组件文件夹——
#   out\release\APTool.exe  入口（薄启动器，单文件；负责拉起 app\XingYuan.App.exe）
#   out\release\app\        界面（XingYuan.App.exe + 自包含运行时）
#   out\release\worker\     采集服务（含 data\map 与 anchors.json 等随包资产）
#   out\release\updater\    独立更新器
# 根下只允许这一个文件和三个文件夹（「校验产物」一步有门禁）；脚本里的路径一律相对仓库根，不写机器绝对路径。
# 用法： pwsh scripts\publish-selfcontained.ps1            # Release, win-x64
#        pwsh scripts\publish-selfcontained.ps1 -Out out\release-debug -Configuration Debug
#
# 任务注册：`capture.smoke` 常驻注册（产品功能，只验帧、不发输入）；`capture.longrun` / `demo.actions` 只在 `--selftest` 开启时注册。
# App 拉起 Worker 已带 `--selftest off`，所以发布包不含会真发鼠标事件的 `demo.actions`，而「冒烟」按钮（只发 `capture.smoke`）仍可用。
param(
    [string]$Out = "out\release",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
    New-Item -ItemType Directory -Path $Out -Force | Out-Null

    # Worker 单独发布到 worker\：自包含，App 崩溃/被杀也能独立存活一小会儿（由 Job Object 收尾）。
    # 发布根下只有一个入口 APTool.exe 加 app\、worker\、updater\ 三个文件夹，每个组件各占一个：不能和 App 同目录
    # （两份 runtime 的 coreclr/hostfxr 会互相覆盖），也不能把文件丢回根目录。
    Write-Host "[1/5] publish Worker (self-contained, R2R)"
    dotnet publish "src\XingYuan.Worker\XingYuan.Worker.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o "$Out\worker" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Worker publish failed" }

    Write-Host "[2/5] publish App (self-contained, R2R) -> app\"
    New-Item -ItemType Directory -Path "$Out\app" -Force | Out-Null
    dotnet publish "src\XingYuan.App\XingYuan.App.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o "$Out\app" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "App publish failed" }

    # 独立更新器：App 不能覆盖自己的文件，退出后也没法继续干活，覆盖交给它。
    # 单文件自包含（不打散成一目录）：App 会把它整包复制到临时目录再运行，文件越少越不容易漏。
    Write-Host "[3/5] publish Updater (self-contained, single file)"
    dotnet publish "src\XingYuan.Updater\XingYuan.Updater.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -o "$Out\updater" | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Updater publish failed" }

    # 发布根入口 APTool.exe：自包含 .NET 的运行时 DLL 必须和 exe 同目录，根上这个只能是薄启动器
    # （单文件 + 裁剪），它转手拉起 app\XingYuan.App.exe，命令行原样转交，拉起后自己立即退出。
    # 先发到临时子目录再搬出来：单文件发布也会留杂项，不能让它们落到发布根。
    Write-Host "[4/5] publish 入口 APTool.exe (single file launcher)"
    $launcherStaging = Join-Path $Out "_launcher"
    dotnet publish "src\XingYuan.Launcher\XingYuan.Launcher.csproj" -c $Configuration -r $Runtime `
        --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $launcherStaging | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Launcher publish failed" }
    if (-not (Test-Path (Join-Path $launcherStaging "APTool.exe"))) {
        throw "入口 exe 没生成：$(Join-Path $launcherStaging 'APTool.exe')"
    }
    Move-Item -LiteralPath (Join-Path $launcherStaging "APTool.exe") -Destination (Join-Path $Out "APTool.exe") -Force
    Remove-Item -LiteralPath $launcherStaging -Recurse -Force

    Write-Host "[5/5] 校验产物"
    $checks = @(
        "$Out\APTool.exe",
        "$Out\app\XingYuan.App.exe",
        "$Out\worker\XingYuan.Worker.exe",
        "$Out\worker\XingYuan.Core.dll",
        # WGC 主路径的硬依赖：WinRT 投影运行时 + D3D11/DXGI 封装。缺任何一个，包在目标机上会
        # “能启动、一开采集就 capture-failed”，所以发布即校验，不留到用户机器上才发现。
        "$Out\worker\Microsoft.Windows.SDK.NET.dll",
        "$Out\worker\WinRT.Runtime.dll",
        "$Out\worker\Vortice.Direct3D11.dll",
        # SQLite 原生库。缺了它 Worker 一写台账就崩，是自包含发布里最容易漏的资产。
        "$Out\worker\e_sqlite3.dll",
        "$Out\worker\Vortice.DXGI.dll",
        # 场景锚点与拾取模板：识别能力的唯一输入。缺了不会崩，但“看得见却认不出/不会点”，
        # 而这类缺失在开发机上永远发现不了（开发机输出目录里有）。发布即校验。
        "$Out\worker\anchors.json",
        "$Out\worker\interact.json",
        # 传送全流程（1-7）的两份输入：模板白名单 + 地图包。缺模板 → teleport-templates-missing，
        # 缺包 → map-package-missing，都是 fail-closed，所以发布就得拦住，不能等到真机上看任务失败。
        "$Out\worker\teleport.json",
        "$Out\worker\data\map\manifest.json",
        # 独立更新器：设置页的「下载并覆盖」靠它，缺了就只能拒绝更新（不再退回 App 自己覆盖自己）。
        "$Out\updater\XingYuan.Updater.exe"
    )
    foreach ($path in $checks) {
        if (-not (Test-Path $path)) { throw "产物缺失：$path" }
    }

    # 布局门禁：发布根照「星原地图助手 发布版」的规矩——根下只允许入口 APTool.exe 一个文件，
    # 以及 app\、worker\、updater\ 三个文件夹。谁以后又把 exe 或资产丢回根目录，这里当场红。
    $allowedTop = @("app", "worker", "updater")
    $allowedFiles = @("APTool.exe")
    $strayFiles = @(Get-ChildItem $Out -File -Force | Where-Object { $allowedFiles -notcontains $_.Name })
    if ($strayFiles.Count -gt 0) {
        throw "发布根下只允许 APTool.exe 一个文件，多出：$(($strayFiles | ForEach-Object Name) -join ', ')（请放进 app\、worker\ 或 updater\）"
    }
    $strayDirs = @(Get-ChildItem $Out -Directory -Force | Where-Object { $allowedTop -notcontains $_.Name })
    if ($strayDirs.Count -gt 0) {
        throw "发布根下只允许 app\、worker\、updater\ 三个文件夹，多出：$(($strayDirs | ForEach-Object Name) -join ', ')"
    }
    Write-Host "布局通过：根下只有入口 APTool.exe 与 app\、worker\、updater\ 三个文件夹"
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
    $runtimeConfig = Get-ChildItem "$Out\app" -Filter "XingYuan.App.runtimeconfig.json" | Select-Object -First 1
    $workerConfig = Get-ChildItem "$Out\worker" -Filter "XingYuan.Worker.runtimeconfig.json" | Select-Object -First 1
    if (-not $workerConfig) { throw "缺少 Worker 的 runtimeconfig，worker 无法独立启动" }
    foreach ($cfg in @($runtimeConfig, $workerConfig)) {
        if (-not $cfg) { throw "缺少 runtimeconfig：$($cfg.Name)" }
        $json = Get-Content $cfg.FullName -Raw | ConvertFrom-Json
        if ($json.runtimeOptions.frameworks) {
            throw "仍是框架依赖发布（$($cfg.Name) 含 frameworks），目标机没装 .NET 10 会启动失败"
        }
    }

    # 3-5 视觉补丁：默认发行目录里**不能**出现补丁 EXE（它是独立工具，走 scripts\publish-visualpatch.ps1），
    # 出现在主包里就意味着它跟主程序一起升级/降级，色板与识别组件就再也对不上版本。
    $strayPatch = Get-ChildItem $Out -Recurse -Filter "XingYuan.VisualPatch.exe" -File
    if ($strayPatch) {
        throw "主发行目录里出现了视觉补丁 EXE（$(($strayPatch | ForEach-Object FullName) -join ', ')）：它是独立工具，请用 scripts\publish-visualpatch.ps1 单独发布"
    }

    # 3-4 OCR：清单是随包识别引擎与模型的唯一身份来源。默认发行**不带**二进制（本机/CI 才装），
    # 一旦带了就必须能按清单验哈希——sha256 还是 null 表示「尚未首次下载回填」，
    # 那就等于拿一个未校验的引擎去识别用户截图，宁可不发。
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $ocrManifest = Join-Path $repoRoot "data\ocr\manifest.json"
    if (-not (Test-Path $ocrManifest)) { throw "缺少 OCR 清单：$ocrManifest" }
    # 注意：清单里 engine 与 models[] 都有 release/license/sha256，PS 5.1 的 ConvertFrom-Json 遇到同名键会直接抛
    # （它按整份文档去重），所以这里不走 JSON 解析器，改成按字段正则取值——规则少，坏处只是没法通用。
    $ocrRaw = Get-Content $ocrManifest -Raw
    if ($ocrRaw -notmatch '"schema"\s*:\s*"xingyuan\.ocr/1"') { throw "OCR 清单 schema 不认识（应为 xingyuan.ocr/1）：$ocrManifest" }
    $ocrBinary = Join-Path $workerRoot "ocr\tesseract\tesseract.exe"
    if (Test-Path $ocrBinary) {
        $engineBlock = [regex]::Match($ocrRaw, '(?s)"engine"\s*:\s*\{.*?\n  \}').Value
        $engineHash = [regex]::Match($engineBlock, '"sha256"\s*:\s*"(?<h>[0-9a-fA-F]{64})"').Groups['h'].Value
        if (-not $engineHash) { throw "包内带了 tesseract.exe，但清单 engine.sha256 仍是 null：先回填哈希再发布" }
        $actualHash = (Get-FileHash $ocrBinary -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualHash -ne $engineHash.ToLowerInvariant()) {
            throw "tesseract.exe 哈希与清单不符：清单 $engineHash，实际 $actualHash"
        }
        foreach ($match in [regex]::Matches($ocrRaw, '"file"\s*:\s*"(?<f>[^"]+\.traineddata)"')) {
            $modelFile = Join-Path $workerRoot ($match.Groups['f'].Value -replace "/", "\")
            if (-not (Test-Path $modelFile)) { throw "带了识别引擎但缺模型：$modelFile" }
        }
        Write-Host "OCR 随包二进制与模型哈希校验通过"
    }
    else {
        Write-Host "OCR：本包未带识别引擎（界面按 ocr-unavailable 降级），清单已校验"
    }

    $rootExe = Join-Path $Out "APTool.exe"
    $size = (Get-Item -LiteralPath $rootExe).Length / 1MB
    Write-Host ("  {0}  {1,5} 个文件  {2,7:N1} MB" -f "APTool.exe", 1, $size)
    foreach ($folder in $allowedTop) {
        $path = Join-Path $Out $folder
        $files = @(Get-ChildItem $path -Recurse -File)
        $mb = ($files | Measure-Object Length -Sum).Sum / 1MB
        $size += $mb
        Write-Host ("  {0}\  {1,5} 个文件  {2,7:N1} MB" -f $folder, $files.Count, $mb)
    }
    Write-Host ("完成：{0}  入口 + 三个文件夹合计 {1:N1} MB" -f (Resolve-Path $Out), $size)
    Write-Host "入口：$Out\APTool.exe（由它拉起 app\XingYuan.App.exe；app\、worker\、updater\ 必须与入口同级，别单独移动）"
}
finally {
    Pop-Location
}

