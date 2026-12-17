@echo off
setlocal EnableExtensions
chcp 65001 >nul
title Watchi M 自定义安装位置引导

set "SETUP_EXE=%~dp0WatchiM-win-Setup.exe"
if not exist "%SETUP_EXE%" (
    echo [错误] 未在当前目录找到 WatchiM-win-Setup.exe。
    echo 请将本脚本与 WatchiM-win-Setup.exe 放在同一个文件夹后再双击运行。
    echo.
    pause
    exit /b 1
)

echo 请在弹出的窗口中选择 Watchi M 的安装文件夹（例如 D:\Apps）...
for /f "usebackq delims=" %%I in (`powershell -NoProfile -ExecutionPolicy Bypass -Command "$sh = New-Object -ComObject Shell.Application; $f = $sh.BrowseForFolder(0, '请选择 Watchi M 安装目录（非空目录将自动新建 WatchiM 子文件夹）', 0x0041); if ($f) { Write-Output $f.Self.Path }"`) do set "PICKED=%%I"

if not defined PICKED (
    echo 已取消选择安装目录。
    exit /b 0
)

for /f "usebackq delims=" %%I in (`powershell -NoProfile -ExecutionPolicy Bypass -Command "$p = '%PICKED%'.TrimEnd('\','/'); if ($p.Length -eq 2 -and $p[1] -eq ':') { $p = $p + '\WatchiM' } else { $leaf = Split-Path $p -Leaf; if ($leaf -ne 'WatchiM' -and $leaf -ne 'Watchi M' -and (Test-Path $p) -and @(Get-ChildItem -LiteralPath $p -Force -ErrorAction SilentlyContinue).Count -gt 0) { $p = Join-Path $p 'WatchiM' } }; Write-Output $p"`) do set "TARGET_DIR=%%I"

if not defined TARGET_DIR (
    echo [错误] 无法解析所选安装路径。
    pause
    exit /b 1
)

echo.
echo 即将安装 Watchi M 到：
echo   %TARGET_DIR%
echo.
"%SETUP_EXE%" --installto "%TARGET_DIR%"
set "RC=%errorlevel%"
if not "%RC%"=="0" (
    echo.
    echo [提示] 安装程序返回退出码 %RC%。
    pause
)
exit /b %RC%
