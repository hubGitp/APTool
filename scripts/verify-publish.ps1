<#
.SYNOPSIS
    校验发布目录是否完整、可自启动、且不依赖源码目录。

.DESCRIPTION
    1. 检查关键文件与 publish-manifest.json（含地图 / 定位器 / 内置 Python）；
    2. 把发布目录复制到不含 src 的临时路径；
    3. 在该干净路径运行 worker\XingYuan.Worker.exe --selftest，必须退出 0；
    4. 在干净路径用内置 python 校验 import cv2, numpy（可用 -SkipPythonImport 跳过）；
    5. 检查 App 能在干净路径启动（最小启动检查，见 -SkipApp）。
#>
param(
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [switch]$SkipApp,
    [switch]$SkipPythonImport,
    [int]$AppStartupSeconds = 12
)

$ErrorActionPreference = 'Stop'
$PublishDir = [System.IO.Path]::GetFullPath($PublishDir)
if (-not (Test-Path -LiteralPath $PublishDir -PathType Container)) {
    throw "PublishDir not found: $PublishDir"
}

$failures = [System.Collections.Generic.List[string]]::new()
function Check-File {
    param([string]$Path, [string]$Why)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        $failures.Add("missing ($Why): $Path")
    }
}

Check-File (Join-Path $PublishDir 'XingYuan.App.exe') 'app entry point'
Check-File (Join-Path $PublishDir 'XingYuan.App.runtimeconfig.json') 'app runtime config'
Check-File (Join-Path $PublishDir 'coreclr.dll') 'self-contained runtime'
Check-File (Join-Path $PublishDir 'hostfxr.dll') 'self-contained host'
Check-File (Join-Path $PublishDir 'worker\XingYuan.Worker.exe') 'worker entry point'
Check-File (Join-Path $PublishDir 'worker\XingYuan.Worker.runtimeconfig.json') 'worker runtime config'
Check-File (Join-Path $PublishDir 'publish-manifest.json') 'publish manifest'
Check-File (Join-Path $PublishDir 'locator\navpos3.py') 'locator script'
Check-File (Join-Path $PublishDir 'maps\meta.json') 'map metadata'
Check-File (Join-Path $PublishDir 'maps\routes.json') 'route data'
Check-File (Join-Path $PublishDir 'python\python.exe') 'bundled python runtime'

# meta.json 里声明的整图必须都在包里
$mapMetaPath = Join-Path $PublishDir 'maps\meta.json'
if (Test-Path -LiteralPath $mapMetaPath -PathType Leaf) {
    $mapMeta = Get-Content -LiteralPath $mapMetaPath -Raw | ConvertFrom-Json
    foreach ($prop in $mapMeta.PSObject.Properties) {
        $rel = $prop.Value.match.file
        if ([string]::IsNullOrWhiteSpace($rel)) { $rel = $prop.Value.file }
        Check-File (Join-Path $PublishDir ('maps\' + ($rel -replace '/', '\'))) "map image $($prop.Name)"
    }
}

if ($failures.Count -gt 0) {
    Write-Host 'verify-publish FAILED:' -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  $f" -ForegroundColor Red }
    exit 2
}

# 清单内容检查：自包含、win-x64，且地图确实已接入。
$manifest = Get-Content -LiteralPath (Join-Path $PublishDir 'publish-manifest.json') -Raw | ConvertFrom-Json
if ($manifest.runtime -ne 'win-x64') { $failures.Add("manifest runtime is '$($manifest.runtime)', expected win-x64") }
if ($manifest.selfContained -ne $true) { $failures.Add('manifest selfContained is not true') }
if ($manifest.mapIntegrated -ne $true) { $failures.Add('manifest must claim map integration (mapIntegrated=true)') }
if ($manifest.locator -ne 'locator') { $failures.Add("manifest locator is '$($manifest.locator)', expected locator") }
if ($manifest.python -ne 'python') { $failures.Add("manifest python is '$($manifest.python)', expected python") }
if ($manifest.entryPoint -ne 'XingYuan.App.exe') { $failures.Add("manifest entryPoint is '$($manifest.entryPoint)'") }
if ($manifest.worker -ne 'worker/XingYuan.Worker.exe') { $failures.Add("manifest worker is '$($manifest.worker)'") }
if ($null -eq $manifest.maps -or $manifest.maps.count -lt 1) { $failures.Add('manifest maps entry is missing or empty') }

if ($failures.Count -gt 0) {
    Write-Host 'verify-publish FAILED (manifest):' -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  $f" -ForegroundColor Red }
    exit 2
}

# ---- 干净目录验证：不含 src，Worker --selftest 必须退出 0 ----
$clean = Join-Path ([System.IO.Path]::GetTempPath()) ("xingyuan-verify-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $clean -Force | Out-Null
try {
    Copy-Item -Path (Join-Path $PublishDir '*') -Destination $clean -Recurse -Force
    if (Test-Path -LiteralPath (Join-Path $clean 'src')) { throw 'clean directory unexpectedly contains src' }

    $workerExe = Join-Path $clean 'worker\XingYuan.Worker.exe'
    Write-Host "Running worker selftest in clean dir: $workerExe"
    $proc = Start-Process -FilePath $workerExe -ArgumentList '--selftest' -NoNewWindow -PassThru `
        -RedirectStandardOutput (Join-Path $clean 'selftest.out') -RedirectStandardError (Join-Path $clean 'selftest.err')
    if (-not $proc.WaitForExit(30000)) {
        try { $proc.Kill($true) } catch { }
        $failures.Add('worker --selftest did not exit within 30s')
    } elseif ($proc.ExitCode -ne 0) {
        $out = (Get-Content -LiteralPath (Join-Path $clean 'selftest.out') -Raw -ErrorAction SilentlyContinue)
        $err = (Get-Content -LiteralPath (Join-Path $clean 'selftest.err') -Raw -ErrorAction SilentlyContinue)
        $failures.Add("worker --selftest exit code $($proc.ExitCode)`nstdout: $out`nstderr: $err")
    } else {
        Write-Host 'worker --selftest exit 0'
    }

    # ---- 内置 Python 依赖校验：发布版不允许依赖系统 Python ----
    if (-not $SkipPythonImport) {
        $pyExe = Join-Path $clean 'python\python.exe'
        Write-Host "Checking bundled python imports in clean dir: $pyExe"
        $pyOut = & $pyExe -c 'import numpy, cv2; print("numpy", numpy.__version__, "cv2", cv2.__version__)' 2>&1
        if ($LASTEXITCODE -ne 0) {
            $failures.Add("bundled python cannot import numpy/cv2 (exit $LASTEXITCODE): $pyOut")
        } else {
            Write-Host "bundled python OK: $pyOut"
        }
    }

    # ---- App 最小启动检查 ----
    if (-not $SkipApp) {
        $appExe = Join-Path $clean 'XingYuan.App.exe'
        Write-Host "Starting App in clean dir for $AppStartupSeconds s: $appExe"
        $app = Start-Process -FilePath $appExe -PassThru
        $appPid = $app.Id
        $ownedWorkerIds = @()
        Start-Sleep -Seconds $AppStartupSeconds

        # 只记录本次验证启动的 App 直接拉起的 Worker；绝不按进程名清理用户已有的实例。
        try {
            $ownedWorkerIds = @(Get-CimInstance Win32_Process -Filter "Name='XingYuan.Worker.exe'" |
                Where-Object { $_.ParentProcessId -eq $appPid } |
                Select-Object -ExpandProperty ProcessId)
        } catch {
            $failures.Add("无法检查本次 App 的 Worker 子进程：$($_.Exception.Message)")
        }

        if ($app.HasExited) {
            $failures.Add("App exited during startup check with code $($app.ExitCode)")
        } else {
            Write-Host 'App stayed alive; stopping it'
            # /T 只终止本次 App 及其子进程树；不影响用户另一个星原工具实例。
            $taskkill = Join-Path $env:SystemRoot 'System32\taskkill.exe'
            if (Test-Path -LiteralPath $taskkill) {
                & $taskkill /PID $appPid /T /F 2>&1 | Out-Null
            } else {
                try { $app.Kill($true) } catch { }
            }
        }

        Start-Sleep -Seconds 2
        $remaining = @($ownedWorkerIds | ForEach-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue })
        if ($remaining.Count -gt 0) {
            $failures.Add("worker processes owned by this verification remained: $($remaining.Count)")
            foreach ($o in $remaining) { try { $o.Kill($true) } catch { } }
        }
    }
} finally {
    Remove-Item -LiteralPath $clean -Recurse -Force -ErrorAction SilentlyContinue
}

if ($failures.Count -gt 0) {
    Write-Host 'verify-publish FAILED:' -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  $f" -ForegroundColor Red }
    exit 2
}

Write-Host 'verify-publish OK'
exit 0
