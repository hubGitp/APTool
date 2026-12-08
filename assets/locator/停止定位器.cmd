@echo off
title 停止定位器
cd /d "%~dp0"
echo 正在停止定位器进程（navpos2/navpos3）...
powershell -NoProfile -Command "Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'python.exe' -and $_.CommandLine -match 'navpos3|navpos2' } | ForEach-Object { Write-Host ('  stop pid ' + $_.ProcessId); Stop-Process -Id $_.ProcessId -Force }"
echo 已处理完成（若上面没有列出任何进程，说明本来就没在跑）。
ping -n 4 127.0.0.1 >nul