#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Builds and installs pr-copilot locally for development/testing.

.DESCRIPTION
    Publishes a Release build, then renames the running PrCopilot binary to
    a backup name (which gets cleaned up on next startup) and copies
    the new build in place. Just restart your Copilot CLI session afterward.

#>
param(
)
$ErrorActionPreference = "Stop"

$RepoRoot = $PSScriptRoot
if ($IsWindows) {
    $InstallDir = Join-Path $env:USERPROFILE ".copilot" "mcp-servers" "pr-copilot"
} else {
    $InstallDir = Join-Path $env:HOME ".copilot" "mcp-servers" "pr-copilot"
}
$StagingDir = Join-Path ([System.IO.Path]::GetTempPath()) "pr-copilot-staging"

# Detect platform RID
if ($IsWindows) {
    $rid = "win-x64"
    $exeName = "PrCopilot.exe"
    $ext = ".exe"
} elseif ($IsMacOS) {
    $arch = uname -m
    $rid = if ($arch -eq "arm64") { "osx-arm64" } else { "osx-x64" }
    $exeName = "PrCopilot"
    $ext = ""
} else {
    Write-Error "Unsupported platform. pr-copilot currently supports Windows and macOS."
    exit 1
}

$ExePath = Join-Path $InstallDir $exeName

# Compute dev version from latest git tag
git -C $RepoRoot fetch --tags --quiet 2>$null
$latestTag = git -C $RepoRoot tag --list 'v*' --sort=-v:refname | Select-Object -First 1
if ($latestTag) {
    $ver = $latestTag -replace '^v', ''
    $parts = $ver -split '\.'
    $nextPatch = [int]$parts[2] + 1
    $prefix = "$($parts[0]).$($parts[1]).$nextPatch"
} else {
    $prefix = "0.1.0"
}
$seconds = [int]([datetime]::Now - [datetime]::Today).TotalSeconds
$devVersion = "$prefix-dev.$([datetime]::Now.ToString('yyyyMMdd')).$seconds"
Write-Host "📋 Version: $devVersion" -ForegroundColor DarkGray

Write-Host "🔨 Building Release..." -ForegroundColor Cyan
$csprojPath = Join-Path $RepoRoot "PrCopilot" "src" "PrCopilot" "PrCopilot.csproj"
dotnet publish $csprojPath `
    -c Release -r $rid --self-contained `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$devVersion `
    -o $StagingDir --nologo -v quiet

if ($LASTEXITCODE -ne 0) {
    Write-Error "Build failed."
    exit 1
}

Write-Host "📂 Installing to $InstallDir..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null

# Rename every existing staged file (exe, pdb, etc.) with next available .old.N suffix before
# copying. Windows allows renaming a file a running process still has open (e.g. a loaded pdb)
# even though overwriting it in place is refused, so this works without closing other instances.
Get-ChildItem -Path $StagingDir -File | ForEach-Object {
    $existingTarget = Join-Path $InstallDir $_.Name
    if (Test-Path $existingTarget) {
        $n = 0
        do {
            $bakTarget = if ($n -eq 0) {
                Join-Path $InstallDir "$($_.BaseName).old$($_.Extension)"
            } else {
                Join-Path $InstallDir "$($_.BaseName).old.$n$($_.Extension)"
            }
            $n++
        } while (Test-Path $bakTarget)
        try {
            Rename-Item $existingTarget $bakTarget -Force
            Write-Host "  Renamed $($_.Name) → $(Split-Path $bakTarget -Leaf)" -ForegroundColor DarkGray
        } catch {
            Write-Warning "Could not rename existing $($_.Name). Close any running instances and retry."
            exit 1
        }
    }
}

Copy-Item -Path (Join-Path $StagingDir "*") -Destination $InstallDir -Force -Recurse
Remove-Item $StagingDir -Recurse -Force -ErrorAction SilentlyContinue

# Write version sidecar for viewer update detection
Set-Content -Path (Join-Path $InstallDir "version.txt") -Value $devVersion -NoNewline

# Make binary executable on Unix
if (-not $IsWindows) {
    chmod +x $ExePath
}

Write-Host ""
Write-Host "⚙️  Running setup..." -ForegroundColor Cyan
& $ExePath --setup

Write-Host ""
Write-Host "✅ Installed! Restart your Copilot CLI session to pick up the new build." -ForegroundColor Green
