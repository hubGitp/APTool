param(
    [Parameter(Mandatory = $true)][string]$AppDir,
    [int]$Minutes = 10,
    [int]$SampleSeconds = 15,
    [string]$OutputCsv = ""
)
$ErrorActionPreference = 'Stop'
$appExe = Join-Path $AppDir 'XingYuan.App.exe'
if (-not (Test-Path -LiteralPath $appExe)) { throw "App not found: $appExe" }
if ($Minutes -le 0) { throw 'Minutes must be positive' }
if ($SampleSeconds -lt 1) { throw 'SampleSeconds must be positive' }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if ([string]::IsNullOrWhiteSpace($OutputCsv)) {
    $OutputCsv = Join-Path (Split-Path $PSScriptRoot -Parent) "artifacts\soak\soak-$stamp.csv"
}
$outDir = Split-Path $OutputCsv -Parent
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$app = $null
$rows = @()
$appStarted = Get-Date
try {
    $app = Start-Process -FilePath $appExe -PassThru
    $deadline = (Get-Date).AddSeconds(25)
    do {
        Start-Sleep -Milliseconds 500
        $app.Refresh()
    } while ($app.MainWindowHandle -eq 0 -and (Get-Date) -lt $deadline)
    if ($app.MainWindowHandle -eq 0) { throw 'App window did not appear' }

    $worker = $null
    $workerDeadline = (Get-Date).AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 500
        $worker = Get-Process -Name XingYuan.Worker -ErrorAction SilentlyContinue |
            Where-Object { $_.StartTime -ge $appStarted.AddSeconds(-2) } |
            Sort-Object StartTime -Descending | Select-Object -First 1
    } while ($null -eq $worker -and (Get-Date) -lt $workerDeadline)
    if ($null -eq $worker) { throw 'Worker did not start' }

    $end = (Get-Date).AddMinutes($Minutes)
    $prevWorkerCpu = (Get-Process -Id $worker.Id).TotalProcessorTime
    $prevAppCpu = (Get-Process -Id $app.Id).TotalProcessorTime
    $prevAt = Get-Date
    $cpuCount = [Environment]::ProcessorCount

    while ((Get-Date) -lt $end -and -not $app.HasExited) {
        Start-Sleep -Seconds $SampleSeconds
        $now = Get-Date
        try { $app.Refresh() } catch { }
        try { $worker.Refresh() } catch { }

        $workerAlive = -not $worker.HasExited
        $appAlive = -not $app.HasExited
        $workerCpu = if ($workerAlive) { $worker.TotalProcessorTime } else { $prevWorkerCpu }
        $appCpu = if ($appAlive) { $app.TotalProcessorTime } else { $prevAppCpu }
        $seconds = [Math]::Max(0.001, ($now - $prevAt).TotalSeconds)
        $workerCpuPct = [Math]::Round(($workerCpu - $prevWorkerCpu).TotalSeconds / $seconds / $cpuCount * 100, 1)
        $appCpuPct = [Math]::Round(($appCpu - $prevAppCpu).TotalSeconds / $seconds / $cpuCount * 100, 1)

        $rows += [pscustomobject]@{
            Timestamp = $now.ToString('HH:mm:ss')
            AppAlive = $appAlive
            WorkerAlive = $workerAlive
            WorkerPid = if ($workerAlive) { $worker.Id } else { $worker.Id }
            WorkerWorkingSetMB = if ($workerAlive) { [Math]::Round($worker.WorkingSet64 / 1MB, 1) } else { 0 }
            WorkerPrivateMB = if ($workerAlive) { [Math]::Round($worker.PrivateMemorySize64 / 1MB, 1) } else { 0 }
            WorkerCpuPct = $workerCpuPct
            WorkerHandles = if ($workerAlive) { $worker.HandleCount } else { 0 }
            WorkerThreads = if ($workerAlive) { $worker.Threads.Count } else { 0 }
            AppWorkingSetMB = if ($appAlive) { [Math]::Round($app.WorkingSet64 / 1MB, 1) } else { 0 }
            AppCpuPct = $appCpuPct
        }
        $prevWorkerCpu = $workerCpu
        $prevAppCpu = $appCpu
        $prevAt = $now
    }

    $rows | Export-Csv -LiteralPath $OutputCsv -NoTypeInformation -Encoding UTF8
    $first = $rows | Select-Object -First 1
    $last = $rows | Select-Object -Last 1
    if ($first -and $last) {
        Write-Output ("soak {0} min, samples={1}, worker ws {2}->{3} MB, private {4}->{5} MB, handles {6}->{7}" -f `
            $Minutes, $rows.Count, $first.WorkerWorkingSetMB, $last.WorkerWorkingSetMB, `
            $first.WorkerPrivateMB, $last.WorkerPrivateMB, $first.WorkerHandles, $last.WorkerHandles)
    }
    Write-Output "csv=$OutputCsv"
}
finally {
    if ($app -and -not $app.HasExited) {
        try { $app.CloseMainWindow() | Out-Null } catch { }
        if (-not $app.WaitForExit(15000)) {
            try { $app.Kill($true); $app.WaitForExit(5000) | Out-Null } catch { }
        }
    }
    $left = Get-Process -Name XingYuan.Worker -ErrorAction SilentlyContinue
    Write-Output "remaining_workers=$($left.Count)"
}
