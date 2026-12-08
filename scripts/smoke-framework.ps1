param(
    [Parameter(Mandatory=$true)][long]$WindowHandle,
    [ValidateSet('wgc','bitblt')][string]$Backend = 'wgc'
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$arg = if ($Backend -eq 'bitblt') { '--smoke-bitblt' } else { '--smoke-hwnd' }
& "$root/src/XingYuan.Worker/bin/Release/net10.0-windows10.0.19041.0/XingYuan.Worker.exe" $arg $WindowHandle
exit $LASTEXITCODE
