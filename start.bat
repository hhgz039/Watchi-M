@echo off
setlocal
set "RUNTIME_FOUND=0"
set "DOTNET_CMD=dotnet"
where dotnet >nul 2>nul
if not errorlevel 1 (
    "%DOTNET_CMD%" --list-runtimes 2>nul | findstr /C:"Microsoft.WindowsDesktop.App 10." >nul 2>nul
    if not errorlevel 1 set "RUNTIME_FOUND=1"
)
if "%RUNTIME_FOUND%"=="0" (
    if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
        "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" --list-runtimes 2>nul | findstr /C:"Microsoft.WindowsDesktop.App 10." >nul 2>nul
        if not errorlevel 1 (
            set "RUNTIME_FOUND=1"
            set "DOTNET_ROOT=%LOCALAPPDATA%\Microsoft\dotnet"
        )
    )
)
if "%RUNTIME_FOUND%"=="0" (
    echo [WARN] .NET 10 Windows Desktop Runtime was not detected.
    echo        If launch fails, install it from: https://dotnet.microsoft.com/download/dotnet/10.0
)
if not exist "%~dp0build\Watchi M.exe" (
    call "%~dp0build.bat"
    if errorlevel 1 exit /b 1
)
start "" "%~dp0build\Watchi M.exe" %*
