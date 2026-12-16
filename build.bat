@echo off
setlocal
set "DOTNET_CMD=dotnet"
where dotnet >nul 2>nul
if errorlevel 1 (
    if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
        set "DOTNET_CMD=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
    ) else (
        echo [ERROR] .NET SDK not found in PATH or "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe".
        exit /b 1
    )
)

call :check_sdk
if errorlevel 1 (
    if /i not "%DOTNET_CMD%"=="%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
        if exist "%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe" (
            set "DOTNET_CMD=%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe"
            call :check_sdk
        )
    )
)
if errorlevel 1 (
    echo [ERROR] No compatible .NET 8/9/10 SDK found. Installed SDKs:
    "%DOTNET_CMD%" --list-sdks
    exit /b 1
)

tasklist /FI "IMAGENAME eq Watchi M.exe" 2>nul | find /I "Watchi M.exe" >nul
if not errorlevel 1 (
    echo [ERROR] Watchi M.exe is currently running. Please exit Watchi M completely before building.
    exit /b 1
)

echo Cleaning previous build artifacts...
if exist "%~dp0build" (
    rmdir /s /q "%~dp0build"
)

echo Building Watchi M...
"%DOTNET_CMD%" publish "%~dp0WatchiM.csproj" -c Release -r win-x64 --no-self-contained -o "%~dp0build"
if errorlevel 1 (
    echo [ERROR] Build failed.
    exit /b 1
)
echo [OK] Built: %~dp0build\Watchi M.exe
exit /b 0

:check_sdk
"%DOTNET_CMD%" --list-sdks | findstr /R "^[89]\. ^1[0-9]\." >nul 2>nul
exit /b %errorlevel%
