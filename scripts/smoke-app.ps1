<#
.SYNOPSIS
    App 进程级生命周期 smoke：启动 → 连接 Worker → 关闭 → 无孤儿 Worker；重复实例被拒绝。

.DESCRIPTION
    不点击、不抢焦点、不读写用户真实配置：只启动/关闭进程并观察进程与窗口状态。
    设置 XINGYUAN_NO_PROMPT=1，避免任何提示框弹出。

    检查项：
      1. App 启动后能拉起 Worker；
      2. 第二个实例被拒绝并以 ExitAlreadyRunning(3) 退出，且不拉起第二个 Worker；
      3. 关闭 App 后在预算内退出，且没有残留 Worker。
#>
param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [int]$StartupSeconds = 12,
    [int]$ShutdownSeconds = 15
)

$ErrorActionPreference = 'Stop'
$AppDir = [System.IO.Path]::GetFullPath($AppDir)
$appExe = Join-Path $AppDir 'XingYuan.App.exe'
if (-not (Test-Path -LiteralPath $appExe -PathType Leaf)) { throw "App exe not found: $appExe" }

$env:XINGYUAN_NO_PROMPT = '1'
$failures = [System.Collections.Generic.List[string]]::new()

function Get-WorkerPids {
    @(Get-Process -Name 'XingYuan.Worker' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
}

function Stop-Pids {
    param([int[]]$Pids)
    foreach ($id in $Pids) {
        try { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue } catch { }
    }
}

$baselineWorkers = Get-WorkerPids
$app = $null
$second = $null

try {
    Write-Host "Starting App: $appExe"
    $app = Start-Process -FilePath $appExe -PassThru
    Start-Sleep -Seconds $StartupSeconds

    if ($app.HasExited) {
        $failures.Add("App exited during startup with code $($app.ExitCode)")
    } else {
        $workers = @(Get-WorkerPids | Where-Object { $baselineWorkers -notcontains $_ })
        if ($workers.Count -eq 0) {
            $failures.Add('App did not start a Worker process')
        } else {
            Write-Host "App started worker pid(s): $($workers -join ', ')"
        }

        # ---- 第二个实例必须被拒绝 ----
        Write-Host 'Starting second instance (must be rejected)'
        $second = Start-Process -FilePath $appExe -PassThru
        if (-not $second.WaitForExit(20000)) {
            $failures.Add('second instance did not exit (single instance not enforced)')
            try { $second.Kill($true) } catch { }
        } elseif ($second.ExitCode -ne 3) {
            $failures.Add("second instance exit code $($second.ExitCode), expected 3 (already running)")
        } else {
            Write-Host 'second instance rejected with exit code 3'
        }

        $workersAfter = @(Get-WorkerPids | Where-Object { $baselineWorkers -notcontains $_ })
        if ($workersAfter.Count -gt $workers.Count) {
            $failures.Add("second instance started an extra Worker (was $($workers.Count), now $($workersAfter.Count))")
        }

        # ---- 关闭 App：预算内退出且无孤儿 Worker ----
        Write-Host 'Closing App'
        $closed = $app.CloseMainWindow()
        if (-not $closed) { $failures.Add('CloseMainWindow returned false') }
        if (-not $app.WaitForExit($ShutdownSeconds * 1000)) {
            $failures.Add("App did not exit within $ShutdownSeconds s")
            try { $app.Kill($true) } catch { }
        } else {
            Write-Host "App exited with code $($app.ExitCode)"
        }

        Start-Sleep -Seconds 2
        $leftover = @(Get-WorkerPids | Where-Object { $baselineWorkers -notcontains $_ })
        if ($leftover.Count -gt 0) {
            $failures.Add("orphan worker processes remained: $($leftover -join ', ')")
            Stop-Pids $leftover
        } else {
            Write-Host 'no orphan worker remained'
        }
    }
} finally {
    foreach ($p in @($second, $app)) {
        if ($null -ne $p -and -not $p.HasExited) { try { $p.Kill($true) } catch { } }
    }
    Stop-Pids (@(Get-WorkerPids) | Where-Object { $baselineWorkers -notcontains $_ })
}

if ($failures.Count -gt 0) {
    Write-Host 'smoke-app FAILED:' -ForegroundColor Red
    foreach ($f in $failures) { Write-Host "  $f" -ForegroundColor Red }
    exit 2
}

Write-Host 'smoke-app OK'
exit 0
