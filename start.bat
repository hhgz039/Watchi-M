@echo off
setlocal
set "DOTNET_CMD=dotnet"
where dotnet >nul 2>nul
if errorlevel 1 (
    if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
        set "DOTNET_CMD=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
    ) else (
        set "DOTNET_CMD="
    )
)
if defined DOTNET_CMD (
    "%DOTNET_CMD%" --list-runtimes 2>nul | findstr /C:"Microsoft.WindowsDesktop.App 8." >nul 2>nul
    if errorlevel 1 (
        echo [WARN] .NET 8 Windows Desktop Runtime was not detected via "%DOTNET_CMD%".
        echo        If launch fails, install it from: https://dotnet.microsoft.com/download/dotnet/8.0
    )
)
if not exist "%~dp0build\Watchi M.exe" (
    call "%~dp0build.bat"
    if errorlevel 1 exit /b 1
)
start "" "%~dp0build\Watchi M.exe" %*
