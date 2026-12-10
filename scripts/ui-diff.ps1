# -*- coding: utf-8 -*-
<#
  ui-diff.ps1 —— 设计图与当前实现的并排对比图工具

  -Capture  离屏抓取当前 App 的页面截图（PrintWindow + UIA 切页），存到 docs\设计对比\实现-<页面>.png
  -Compose  调用 scripts\ui-diff-compose.py（PIL），生成 docs\设计对比\对比-<页面>.png
  -ExePath  指定 XingYuan.App.exe；不指定时按 Debug / Release 顺序自动找

  用法：
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/ui-diff.ps1 -Capture -Compose
#>
param(
    [switch]$Capture,
    [switch]$Compose,
    [string]$ExePath
)

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $root 'docs\设计对比'
$designDir = Join-Path $root 'docs\设计图-第一期界面-立绘版'
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir | Out-Null }

# 导航项的 Uid（= UIA AutomationId）与设计图文件一一对应
$pages = @(
    @{ Key = 'task';     Name = '任务页';           Design = '设计图一_任务页.png' },
    @{ Key = 'overview'; Name = '总览';             Design = '设计图二_总览.png' },
    @{ Key = 'settings'; Name = '设置与诊断';       Design = '设计图三_设置与诊断.png' },
    @{ Key = 'assist';   Name = '未接入模块占位页'; Design = '设计图四_未接入模块占位页.png' }
)

function Invoke-Capture {
    Add-Type -AssemblyName System.Drawing
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    if (-not ('W32' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public class W32 {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
}
"@
    }

    $started = $false
    $proc = Get-Process -Name 'XingYuan.App' -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if (-not $proc) {
        $exe = $ExePath
        if (-not $exe) {
            $exe = @(
                (Join-Path $root 'src\XingYuan.App\bin\Debug\net10.0-windows\XingYuan.App.exe'),
                (Join-Path $root 'src\XingYuan.App\bin\Release\net10.0-windows\XingYuan.App.exe')
            ) | Where-Object { Test-Path $_ } | Select-Object -First 1
        }
        if (-not $exe) { Write-Error '没找到 XingYuan.App.exe，请先 dotnet build XingYuan.slnx'; return }
        Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) | Out-Null
        $started = $true
        for ($i = 0; $i -lt 60; $i++) {
            Start-Sleep -Milliseconds 500
            $proc = Get-Process -Name 'XingYuan.App' -ErrorAction SilentlyContinue |
                Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
            if ($proc) { break }
        }
        if (-not $proc) { Write-Error 'App 启动后 30 秒内没有主窗口'; return }
        Start-Sleep -Milliseconds 1500
    }

    $win = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
    $listCond = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        [System.Windows.Automation.ControlType]::List)
    $lists = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $listCond)
    foreach ($page in $pages) {
        $cond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $page.Key)
        $el = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
        if (-not $el) { Write-Warning ('导航里没找到 ' + $page.Key + '，跳过 ' + $page.Name); continue }
        try {
            $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        } catch {
            Write-Warning ('选中 ' + $page.Key + ' 失败：' + $_.Exception.Message); continue
        }
        Start-Sleep -Milliseconds 800

        # 校验：确认这一页确实被选中；否则截图会错标成上一页
        $selectedId = ''
        foreach ($l in $lists) {
            try {
                $sel = $l.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
                foreach ($s in $sel) { if ($s.Current.AutomationId) { $selectedId = $s.Current.AutomationId } }
            } catch { }
        }
        if ($selectedId -ne $page.Key) {
            Write-Warning ('切页后选中项是 "' + $selectedId + '"，不是 ' + $page.Key + '，本页截图可能错标')
        }

        $h = $proc.MainWindowHandle
        $r = [W32+RECT]::new()
        [W32]::GetWindowRect($h, [ref]$r) | Out-Null
        $w = $r.Right - $r.Left
        $ht = $r.Bottom - $r.Top
        if ($w -le 0 -or $ht -le 0) { Write-Warning '窗口尺寸异常，跳过'; continue }

        $bmp = New-Object System.Drawing.Bitmap($w, $ht)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        $ok = [W32]::PrintWindow($h, $hdc, 2)   # 2 = PW_RENDERFULLCONTENT
        $g.ReleaseHdc($hdc)
        $g.Dispose()
        $file = Join-Path $outDir ('实现-' + $page.Name + '.png')
        $bmp.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        Write-Output ('抓取 ' + $page.Name + ' -> ' + $file + ' ' + $w + 'x' + $ht + ' ok=' + $ok + ' 选中=' + $selectedId)
    }

    if ($started) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Write-Output '已关闭本次启动的 App'
    }
}

function Invoke-Compose {
    $py = (Get-Command python -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    if (-not $py) { Write-Error '没找到 python（需要 Pillow）'; return }
    $script = Join-Path $PSScriptRoot 'ui-diff-compose.py'
    $args = @($script, $outDir, $outDir)
    foreach ($page in $pages) {
        $design = Join-Path $designDir $page.Design
        if (-not (Test-Path $design)) { Write-Warning ('缺少设计图 ' + $design); continue }
        $args += $page.Name
        $args += $design
    }
    & $py @args
    if ($LASTEXITCODE -ne 0) { Write-Error ('合成失败，退出码 ' + $LASTEXITCODE) }
}

if ($Capture) { Invoke-Capture }
if ($Compose) { Invoke-Compose }
if (-not $Capture -and -not $Compose) { Write-Output '用法：ui-diff.ps1 -Capture -Compose [-ExePath <exe>]' }
