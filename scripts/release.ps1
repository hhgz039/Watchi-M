[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    # Confirmed formal default: self-contained (zero runtime dependency, avoids missing .NET Desktop Runtime dialogs).
    [ValidateSet("self-contained", "framework-dependent")]
    [string]$PublishMode = "self-contained",

    [string]$OutputDir = "Releases",

    [string]$Channel = "win",

    [string]$ReleaseNotes = "",

    [ValidateSet("BestSpeed", "BestSize", "None")]
    [string]$DeltaMode = "BestSpeed"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Validate strict SemVer 2.0 (rejects 4-part versions like 1.2.0.1).
$semVerPattern = '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$'
if ($Version -notmatch $semVerPattern) {
    throw "Invalid SemVer version '$Version'. Expected format like '1.3.0' or '1.3.0-beta.1' (4-part versions are not allowed)."
}

$major = $Matches[1]
$minor = $Matches[2]
$patch = $Matches[3]
$dotNetVersion = "$major.$minor.$patch.0"

$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot "WatchiM.csproj"
$iconPath = Join-Path $repoRoot "Assets\watchi_m.ico"
$packId = "WatchiM"
$packTitle = "Watchi M"
$mainExe = "Watchi M.exe"
$runtimeId = "win-x64"
$frameworkBootStrap = "net10.0-x64-desktop"

if (-not (Test-Path $csprojPath)) {
    throw "Project file not found: $csprojPath"
}
if (-not (Test-Path $iconPath)) {
    throw "Icon file not found: $iconPath"
}

if ($OutputDir -match '^[A-Za-z]:[\\/]|^\\\\') {
    $resolvedOutputDir = $OutputDir
} else {
    $resolvedOutputDir = Join-Path $repoRoot $OutputDir
}

# Never delete or clear OutputDir so historical full packages and delta baselines stay intact.
if (-not (Test-Path $resolvedOutputDir)) {
    New-Item -ItemType Directory -Path $resolvedOutputDir -Force | Out-Null
}

$dotnetCmd = "dotnet"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $localDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
    if (Test-Path $localDotnet) {
        $dotnetCmd = $localDotnet
    } else {
        throw ".NET SDK not found in PATH or '$localDotnet'."
    }
} else {
    $localDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
    $sdks = & $dotnetCmd --list-sdks 2>$null
    if (-not $sdks -and (Test-Path $localDotnet)) {
        $dotnetCmd = $localDotnet
    }
}

$stageDir = Join-Path $repoRoot (Join-Path "obj\velopack-stage" "$PublishMode-$Version")
if (Test-Path $stageDir) {
    Remove-Item $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

$selfContainedFlag = if ($PublishMode -eq "self-contained") { "true" } else { "false" }

Write-Host "=== Watchi M Velopack Release Build ==="
Write-Host "Version        : $Version (Assembly/FileVersion: $dotNetVersion)"
Write-Host "PublishMode    : $PublishMode (self-contained=$selfContainedFlag)"
Write-Host "PackId / Title : $packId / $packTitle"
Write-Host "MainExe        : $mainExe"
Write-Host "Channel / RID  : $Channel / $runtimeId"
Write-Host "OutputDir      : $resolvedOutputDir"
Write-Host "DeltaMode      : $DeltaMode"
Write-Host "Dotnet         : $dotnetCmd"

Push-Location $repoRoot
try {
    & $dotnetCmd tool restore
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet tool restore failed with exit code $LASTEXITCODE."
    }

    $publishArgs = @(
        "publish", $csprojPath,
        "-c", "Release",
        "-r", $runtimeId,
        "--self-contained", $selfContainedFlag,
        "-p:Version=$Version",
        "-p:InformationalVersion=$Version",
        "-p:IncludeSourceRevisionInInformationalVersion=false",
        "-p:AssemblyVersion=$dotNetVersion",
        "-p:FileVersion=$dotNetVersion",
        "-o", $stageDir
    )

    Write-Host "`n[1/2] Publishing application..."
    & $dotnetCmd @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $stagedExe = Join-Path $stageDir $mainExe
    if (-not (Test-Path $stagedExe)) {
        throw "Expected executable '$mainExe' was not produced at '$stagedExe'."
    }

    $vpkArgs = @(
        "vpk", "pack",
        "--packId", $packId,
        "--packVersion", $Version,
        "--packDir", $stageDir,
        "--packTitle", $packTitle,
        "--mainExe", $mainExe,
        "--icon", $iconPath,
        "--channel", $Channel,
        "--runtime", $runtimeId,
        "--delta", $DeltaMode,
        "--outputDir", $resolvedOutputDir
    )

    if ($PublishMode -eq "framework-dependent") {
        $vpkArgs += @("--framework", $frameworkBootStrap)
    }

    if (-not [string]::IsNullOrWhiteSpace($ReleaseNotes)) {
        if (-not (Test-Path $ReleaseNotes)) {
            throw "ReleaseNotes file not found: $ReleaseNotes"
        }
        $vpkArgs += @("--releaseNotes", (Resolve-Path $ReleaseNotes).Path)
    }

    Write-Host "`n[2/2] Packing with Velopack CLI..."
    & $dotnetCmd @vpkArgs
    if ($LASTEXITCODE -ne 0) {
        throw "vpk pack failed with exit code $LASTEXITCODE."
    }

    $customInstallBat = Join-Path $PSScriptRoot "WatchiM-CustomInstall.bat"
    if (Test-Path $customInstallBat) {
        Copy-Item $customInstallBat (Join-Path $resolvedOutputDir "WatchiM-CustomInstall.bat") -Force
    }

    Write-Host "`n[OK] Velopack artifacts created in: $resolvedOutputDir"
    Get-ChildItem $resolvedOutputDir | Select-Object Name, Length | Format-Table -AutoSize
}
finally {
    Pop-Location
    if (Test-Path $stageDir) {
        Remove-Item $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
