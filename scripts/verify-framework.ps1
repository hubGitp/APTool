$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
$dotnetCommand = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($null -ne $dotnetCommand) {
    $dotnetPath = $dotnetCommand.Source
} elseif (Test-Path -LiteralPath 'C:\Program Files\dotnet\dotnet.exe' -PathType Leaf) {
    $dotnetPath = 'C:\Program Files\dotnet\dotnet.exe'
} else {
    throw 'dotnet was not found on PATH or at C:\Program Files\dotnet\dotnet.exe. Install the .NET 10 SDK to run framework verification.'
}
Write-Host "Using dotnet: $dotnetPath"
& $dotnetPath build .\XingYuan.slnx -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
foreach ($suite in @('Unit','Integration','Replay')) {
    & $dotnetPath test ".\tests\XingYuan.Tests.$suite\XingYuan.Tests.$suite.csproj" -c Release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
exit 0
