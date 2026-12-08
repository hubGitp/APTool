<#
.SYNOPSIS
    准备内置 Python 运行时：CPython 3.11 embeddable + numpy 1.26.x + opencv-python-headless 4.9.x。

.DESCRIPTION
    生成 <仓库>\assets\python\python.exe，发布时由 publish.ps1 复制为发布目录的 python\。
    发布版只认这个内置运行时，不依赖系统 Python（开发机缺 python\ 时 App 才回退系统 python）。

    校验方式：python.exe -c "import cv2, numpy"。任何一步失败（下载、get-pip、pip install、import）
    都以非 0 退出码结束并打印真实原因，绝不伪造"已就绪"。

.EXAMPLE
    pwsh -File .\scripts\prepare-locator.ps1
    pwsh -File .\scripts\prepare-locator.ps1 -Force
#>
param(
    [string]$Target = '',
    [string]$PythonVersion = '3.11.9',
    [string]$NumpyVersion = '1.26.4',
    [string]$OpenCvVersion = '4.9.0.80',
    # 内置运行时安装包的固定校验和；升级 Python 版本时必须同步更新。
    [string]$PythonSha256 = '009D6BF7E3B2DDCA3D784FA09F90FE54336D5B60F0E0F305C37F400BF83CFD3B',
    # get-pip.py 是滚动更新的脚本；固定当前内容，避免准备阶段被替换成任意脚本。
    [string]$GetPipSha256 = '356E0D0DE21CDC348C3394084D90939B85E4246C4D14C76AEE6CA4F46646EA98',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Target)) { $Target = Join-Path $root 'assets\python' }
$Target = [System.IO.Path]::GetFullPath($Target)
$pythonExe = Join-Path $Target 'python.exe'

function Test-Runtime {
    param([string]$Exe)
    if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) { return $false }
    $out = & $Exe -c 'import sys, numpy, cv2; print("python", sys.version.split()[0], "numpy", numpy.__version__, "cv2", cv2.__version__)' 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Host "runtime check failed (exit $LASTEXITCODE): $out"
        return $false
    }
    Write-Host "runtime check OK: $out"
    return $true
}

if (-not $Force -and (Test-Runtime $pythonExe)) {
    Write-Host "Python runtime already prepared: $Target"
    exit 0
}

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("xingyuan-python-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp -Force | Out-Null
$exitCode = 0

try {
    $zip = Join-Path $temp "python-$PythonVersion-embed-amd64.zip"
    $url = "https://www.python.org/ftp/python/$PythonVersion/python-$PythonVersion-embed-amd64.zip"
    Write-Host "Downloading $url"
    try {
        Invoke-WebRequest -Uri $url -OutFile $zip -UseBasicParsing
    } catch {
        Write-Host "DOWNLOAD FAILED: $($_.Exception.Message)" -ForegroundColor Red
        Write-Host '内置 Python 运行时未准备完成；请在可联网环境重试，不要用系统 Python 冒充发布版运行时。' -ForegroundColor Red
        $exitCode = 3
    }

    if ($exitCode -eq 0) {
        if (-not (Test-Path -LiteralPath $zip -PathType Leaf) -or (Get-Item -LiteralPath $zip).Length -lt 1000000) {
            Write-Host "DOWNLOAD INCOMPLETE: $zip" -ForegroundColor Red
            $exitCode = 3
        } else {
            $actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
            if ($PythonSha256 -and $actual -ne $PythonSha256) {
                Write-Host "PYTHON SHA256 MISMATCH: expected $PythonSha256, got $actual" -ForegroundColor Red
                $exitCode = 3
            }
        }
    }

    if ($exitCode -eq 0) {
        if (Test-Path -LiteralPath $Target) { Remove-Item -LiteralPath $Target -Recurse -Force }
        New-Item -ItemType Directory -Path $Target -Force | Out-Null
        Expand-Archive -LiteralPath $zip -DestinationPath $Target -Force

        # embeddable 包默认关掉 site：必须打开，否则 pip 与 site-packages 都不可用
        $pth = Get-ChildItem -LiteralPath $Target -Filter 'python*._pth' | Select-Object -First 1
        if ($null -eq $pth) { throw "embeddable 包里没有找到 python*._pth：$Target" }
        $zipName = $pth.BaseName + '.zip'
        @"
$zipName
.
Lib\site-packages
import site
"@ | Set-Content -LiteralPath $pth.FullName -Encoding ASCII
        New-Item -ItemType Directory -Path (Join-Path $Target 'Lib\site-packages') -Force | Out-Null
    }

    if ($exitCode -eq 0) {
        $getPip = Join-Path $temp 'get-pip.py'
        try {
            Invoke-WebRequest -Uri 'https://bootstrap.pypa.io/get-pip.py' -OutFile $getPip -UseBasicParsing
        } catch {
            Write-Host "DOWNLOAD FAILED (get-pip.py): $($_.Exception.Message)" -ForegroundColor Red
            $exitCode = 3
        }

        if ($exitCode -eq 0) {
            $actual = (Get-FileHash -LiteralPath $getPip -Algorithm SHA256).Hash
            if ($GetPipSha256 -and $actual -ne $GetPipSha256) {
                Write-Host "GET-PIP SHA256 MISMATCH: expected $GetPipSha256, got $actual" -ForegroundColor Red
                $exitCode = 3
            }
        }

        if ($exitCode -eq 0) {
            & $pythonExe $getPip --no-warn-script-location
            if ($LASTEXITCODE -ne 0) {
                Write-Host "get-pip failed (exit $LASTEXITCODE)" -ForegroundColor Red
                $exitCode = 4
            }
        }
    }

    if ($exitCode -eq 0) {
        & $pythonExe -m pip install --no-warn-script-location --disable-pip-version-check `
            "numpy==$NumpyVersion" "opencv-python-headless==$OpenCvVersion"
        if ($LASTEXITCODE -ne 0) {
            Write-Host "pip install failed (exit $LASTEXITCODE)" -ForegroundColor Red
            $exitCode = 4
        }
    }

    if ($exitCode -eq 0 -and -not (Test-Runtime $pythonExe)) {
        Write-Host '运行时校验失败：python -c "import cv2, numpy" 未通过。' -ForegroundColor Red
        $exitCode = 5
    }
} catch {
    Write-Host "prepare-locator FAILED: $($_.Exception.Message)" -ForegroundColor Red
    $exitCode = 1
} finally {
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}

if ($exitCode -ne 0) {
    Write-Host "prepare-locator did NOT complete (exit $exitCode)" -ForegroundColor Red
    exit $exitCode
}

Write-Host "Python runtime prepared: $Target"
exit 0
