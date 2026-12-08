@echo off
title 定位器 v3（关闭本窗口即停止）
cd /d "%~dp0"

set "PY=%~dp0..\python\python.exe"
if exist "%PY%" goto run
set "PY=%USERPROFILE%\.dsh\dsh-runtimes\dsh-primary-runtime\dependencies\python\python.exe"
if exist "%PY%" goto run
set "PY=python"

:run
echo 使用解释器: %PY%
echo 采集小地图 -^> 匹配地图 -^> 推送 http://127.0.0.1:17777/position
echo 日志: %~dp0nav3.csv
echo.
"%PY%" -u navpos3.py --fps 25 %*
echo.
echo 定位器已退出（返回码 %ERRORLEVEL%）。
if /i "%~1"=="" pause