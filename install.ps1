<#
.SYNOPSIS
    Sets up the rim-puppet development and testing environment.

.DESCRIPTION
    Installs required tools and optionally configures Doorstop for hot-reload.

    What this script does:
    1. Checks/installs uv (Python package runner)
    2. Pre-installs Python dependencies for tools/puppet.py
    3. Builds the rim-puppet C# mod
    4. Optionally installs UnityDoorstop for hot-reload development

.EXAMPLE
    .\install.ps1              # Standard install
    .\install.ps1 -Doorstop    # Also install Doorstop for hot-reload
    .\install.ps1 -SkipBuild   # Skip the C# build step
#>

param(
    [switch]$Doorstop,
    [switch]$SkipBuild,
    [switch]$Help
)

$ErrorActionPreference = "Stop"

if ($Help) {
    Get-Help $MyInvocation.MyCommand.Path -Detailed
    exit 0
}

$ModRoot = $PSScriptRoot
$ToolsDir = Join-Path $ModRoot "tools"
$PuppetPy = Join-Path $ToolsDir "puppet.py"

Write-Host "rim-puppet installer" -ForegroundColor Cyan
Write-Host "====================" -ForegroundColor Cyan
Write-Host ""

# ── Step 1: Check/install uv ─────────────────────────────────────────────────

Write-Host "[1/4] Checking for uv..." -ForegroundColor Yellow

$uvExe = $null

# Check PATH
$uvPath = Get-Command uv -ErrorAction SilentlyContinue
if ($uvPath) {
    $uvExe = $uvPath.Source
    Write-Host "  Found uv on PATH: $uvExe" -ForegroundColor Green
}

# Check common locations
if (-not $uvExe) {
    $candidates = @(
        "$env:USERPROFILE\.local\bin\uv.exe",
        "$env:USERPROFILE\.cargo\bin\uv.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) {
            $uvExe = $c
            Write-Host "  Found uv at: $uvExe" -ForegroundColor Green
            break
        }
    }
}

if (-not $uvExe) {
    Write-Host "  uv not found. Installing..." -ForegroundColor Yellow
    try {
        irm https://astral.sh/uv/install.ps1 | iex
        # Re-check
        $uvPath = Get-Command uv -ErrorAction SilentlyContinue
        if ($uvPath) {
            $uvExe = $uvPath.Source
        } else {
            $uvExe = "$env:USERPROFILE\.local\bin\uv.exe"
        }
        if (Test-Path $uvExe) {
            Write-Host "  Installed uv: $uvExe" -ForegroundColor Green
        } else {
            Write-Host "  ERROR: uv installation failed. Install manually: https://docs.astral.sh/uv/" -ForegroundColor Red
            exit 1
        }
    }
    catch {
        Write-Host "  ERROR: Failed to install uv: $_" -ForegroundColor Red
        Write-Host "  Install manually: https://docs.astral.sh/uv/" -ForegroundColor Red
        exit 1
    }
}

# ── Step 2: Pre-install Python dependencies ───────────────────────────────────

Write-Host ""
Write-Host "[2/4] Pre-installing Python dependencies..." -ForegroundColor Yellow

try {
    & $uvExe run $PuppetPy status 2>&1 | Out-Null
    Write-Host "  Dependencies installed successfully" -ForegroundColor Green
}
catch {
    Write-Host "  WARNING: Could not pre-install dependencies: $_" -ForegroundColor Yellow
    Write-Host "  Dependencies will be installed on first use" -ForegroundColor Yellow
}

# ── Step 3: Build C# mod ─────────────────────────────────────────────────────

Write-Host ""
Write-Host "[3/4] Building rim-puppet mod..." -ForegroundColor Yellow

if ($SkipBuild) {
    Write-Host "  Skipped (--SkipBuild)" -ForegroundColor Yellow
} else {
    $csproj = Join-Path $ModRoot "1.6\Source\rim-puppet\rim-puppet.csproj"
    if (Test-Path $csproj) {
        try {
            $output = dotnet build $csproj --configuration Release 2>&1
            if ($LASTEXITCODE -eq 0) {
                Write-Host "  Build succeeded" -ForegroundColor Green
            } else {
                Write-Host "  Build failed:" -ForegroundColor Red
                Write-Host $output
            }
        }
        catch {
            Write-Host "  ERROR: dotnet not found. Install .NET SDK: https://dotnet.microsoft.com/download" -ForegroundColor Red
        }
    } else {
        Write-Host "  WARNING: $csproj not found, skipping build" -ForegroundColor Yellow
    }
}

# ── Step 4: RimWorld detection ────────────────────────────────────────────────

Write-Host ""
Write-Host "[4/4] Detecting RimWorld..." -ForegroundColor Yellow

# Infer from mod location: install.ps1 is at <RimWorld>/Mods/rim-puppet/
$rwDir = Split-Path (Split-Path $ModRoot -Parent) -Parent
$rwExe = Join-Path $rwDir "RimWorldWin64.exe"

if (Test-Path $rwExe) {
    Write-Host "  Found RimWorld: $rwExe" -ForegroundColor Green
} else {
    Write-Host "  RimWorld not found at expected location: $rwDir" -ForegroundColor Yellow
    Write-Host "  Make sure this mod is installed in <RimWorld>/Mods/rim-puppet/" -ForegroundColor Yellow
    Write-Host "  Or set RIMWORLD_EXE environment variable" -ForegroundColor Yellow
}

# ── Optional: Doorstop installation ──────────────────────────────────────────

if ($Doorstop) {
    Write-Host ""
    Write-Host "[Optional] Installing UnityDoorstop..." -ForegroundColor Yellow

    if (-not (Test-Path $rwExe)) {
        Write-Host "  ERROR: Cannot install Doorstop without detecting RimWorld location" -ForegroundColor Red
    } else {
        $doorstopScript = Join-Path $ModRoot "install-doorstop.ps1"
        if (Test-Path $doorstopScript) {
            Write-Host "  Running install-doorstop.ps1..." -ForegroundColor Yellow
            & $doorstopScript
        } else {
            # Download and install Doorstop manually
            $doorstopUrl = "https://github.com/NeighTools/UnityDoorstop/releases/latest/download/doorstop_win_x64.zip"
            $doorstopZip = Join-Path $env:TEMP "doorstop.zip"
            $doorstopExtract = Join-Path $env:TEMP "doorstop_extract"

            Write-Host "  Downloading Doorstop from $doorstopUrl..." -ForegroundColor Yellow
            try {
                Invoke-WebRequest -Uri $doorstopUrl -OutFile $doorstopZip
                Expand-Archive -Path $doorstopZip -DestinationPath $doorstopExtract -Force

                # Copy files to RimWorld root
                $filesToCopy = @("winhttp.dll", "doorstop_config.ini")
                foreach ($file in $filesToCopy) {
                    $src = Get-ChildItem -Path $doorstopExtract -Recurse -Filter $file | Select-Object -First 1
                    if ($src) {
                        Copy-Item $src.FullName -Destination $rwDir -Force
                        Write-Host "  Copied $file to $rwDir" -ForegroundColor Green
                    }
                }

                # Clean up
                Remove-Item $doorstopZip -Force -ErrorAction SilentlyContinue
                Remove-Item $doorstopExtract -Recurse -Force -ErrorAction SilentlyContinue

                Write-Host "  Doorstop installed. Use [Reloadable] attribute for hot-reload." -ForegroundColor Green
            }
            catch {
                Write-Host "  ERROR: Failed to download/install Doorstop: $_" -ForegroundColor Red
            }
        }
    }
}

# ── Summary ──────────────────────────────────────────────────────────────────

Write-Host ""
Write-Host "Setup complete!" -ForegroundColor Green
Write-Host ""
Write-Host "Quick start:" -ForegroundColor Cyan
Write-Host "  1. Enable rim-puppet in RimWorld's mod list" -ForegroundColor White
Write-Host "  2. Launch RimWorld" -ForegroundColor White
Write-Host "  3. Test:  uv run tools/puppet.py status" -ForegroundColor White
Write-Host ""
Write-Host "Run tests:" -ForegroundColor Cyan
Write-Host "  uv run tools/puppet.py run-test --file tools/tests/test_pawnstorage_factory.py" -ForegroundColor White
Write-Host ""
