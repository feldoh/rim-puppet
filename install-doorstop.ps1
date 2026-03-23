<#
.SYNOPSIS
    Installs UnityDoorstop + Rimworld-Doorstop into the RimWorld game directory
    to enable Mono debug attachment and hot-reload ([Reloadable] attribute).

.DESCRIPTION
    Downloads three files from GitHub releases and writes doorstop_config.ini:
      winhttp.dll          — NeighTools/UnityDoorstop (DLL proxy that loads Doorstop.dll)
      Doorstop.dll         — pardeike/Rimworld-Doorstop (hot-reload + debug server enabler)
      doorstop_config.ini  — configuration (enables Mono debug on 127.0.0.1:56000)

    The HTTP server in the rim-puppet mod does NOT require Doorstop. This script
    is optional and only needed for:
      • Attaching a C# debugger (Rider, Visual Studio) to the running game
      • Using the [Reloadable] attribute for live method hot-reload

.PARAMETER RimWorldPath
    Path to the RimWorld installation directory (default: E:\Epic\RimWorld).

.PARAMETER HarmonyPath
    Path to the Harmony mod's 0Harmony.dll (used in doorstop_config.ini).
    If not set, the script attempts to auto-detect from common Steam locations.

.EXAMPLE
    .\install-doorstop.ps1
    .\install-doorstop.ps1 -RimWorldPath "C:\Program Files\Steam\steamapps\common\RimWorld"
#>

param(
    [string]$RimWorldPath = "E:\Epic\RimWorld",
    [string]$HarmonyPath  = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# ---------------------------------------------------------------------------
# Release URLs — pin to specific versions for reproducibility
# ---------------------------------------------------------------------------
$UnityDoorstopVersion  = "4.4.0"
$RimworldDoorstopOwner = "pardeike"
$RimworldDoorstopRepo  = "Rimworld-Doorstop"

$WinhttpUrl    = "https://github.com/NeighTools/UnityDoorstop/releases/download/v$UnityDoorstopVersion/win_x64.zip"
$DoorstopApiUrl = "https://api.github.com/repos/$RimworldDoorstopOwner/$RimworldDoorstopRepo/releases/latest"

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
function Write-Step([string]$msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }
function Write-Ok([string]$msg)   { Write-Host "    [OK] $msg" -ForegroundColor Green }
function Write-Warn([string]$msg) { Write-Host "    [!]  $msg" -ForegroundColor Yellow }

function Download-File([string]$url, [string]$dest) {
    Write-Host "    Downloading: $url" -ForegroundColor Gray
    $wc = New-Object System.Net.WebClient
    $wc.Headers.Add("User-Agent", "rim-puppet-installer/1.0")
    $wc.DownloadFile($url, $dest)
    Write-Ok "Saved to: $dest"
}

# ---------------------------------------------------------------------------
# Validate RimWorld path
# ---------------------------------------------------------------------------
Write-Step "Checking RimWorld path"
$exe = Join-Path $RimWorldPath "RimWorldWin64.exe"
if (-not (Test-Path $exe)) {
    Write-Error "RimWorldWin64.exe not found at: $RimWorldPath`nPass -RimWorldPath to override."
}
Write-Ok "Found: $exe"

# ---------------------------------------------------------------------------
# Auto-detect Harmony path if not provided
# ---------------------------------------------------------------------------
if (-not $HarmonyPath) {
    Write-Step "Auto-detecting Harmony 0Harmony.dll"
    $candidates = @(
        (Join-Path $RimWorldPath "Mods\HarmonyMod\Current\Assemblies\0Harmony.dll"),
        "C:\Program Files (x86)\Steam\steamapps\workshop\content\294100\2009463077\Current\Assemblies\0Harmony.dll",
        "C:\Program Files\Steam\steamapps\workshop\content\294100\2009463077\Current\Assemblies\0Harmony.dll"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { $HarmonyPath = $c; break }
    }
    if ($HarmonyPath) {
        Write-Ok "Found Harmony at: $HarmonyPath"
    } else {
        Write-Warn "Could not auto-detect Harmony. doorstop_config.ini will use a placeholder."
        Write-Warn "Edit doorstop_config.ini and set harmony_library to your 0Harmony.dll path."
        $HarmonyPath = "Mods\HarmonyMod\Current\Assemblies\0Harmony.dll"
    }
}

# ---------------------------------------------------------------------------
# Download winhttp.dll from UnityDoorstop
# ---------------------------------------------------------------------------
Write-Step "Downloading UnityDoorstop v$UnityDoorstopVersion (winhttp.dll)"
$tmpZip    = Join-Path $env:TEMP "unity_doorstop_win_x64.zip"
$tmpExtract = Join-Path $env:TEMP "unity_doorstop_extracted"

Download-File $WinhttpUrl $tmpZip

if (Test-Path $tmpExtract) { Remove-Item $tmpExtract -Recurse -Force }
Expand-Archive $tmpZip -DestinationPath $tmpExtract -Force

$winhttpSrc = Join-Path $tmpExtract "winhttp.dll"
if (-not (Test-Path $winhttpSrc)) {
    # Some releases nest files in a subdirectory
    $winhttpSrc = Get-ChildItem $tmpExtract -Recurse -Filter "winhttp.dll" | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $winhttpSrc) { Write-Error "winhttp.dll not found in downloaded archive." }

$winhttpDst = Join-Path $RimWorldPath "winhttp.dll"
Copy-Item $winhttpSrc $winhttpDst -Force
Write-Ok "Installed: $winhttpDst"

# ---------------------------------------------------------------------------
# Download Doorstop.dll from pardeike/Rimworld-Doorstop (latest release)
# ---------------------------------------------------------------------------
Write-Step "Downloading Rimworld-Doorstop (Doorstop.dll)"

$wc = New-Object System.Net.WebClient
$wc.Headers.Add("User-Agent", "rim-puppet-installer/1.0")
$releaseJson = $wc.DownloadString($DoorstopApiUrl) | ConvertFrom-Json
$doorstopAsset = $releaseJson.assets | Where-Object { $_.name -eq "Doorstop.dll" } | Select-Object -First 1

if (-not $doorstopAsset) {
    Write-Error "Could not find Doorstop.dll asset in latest release of $RimworldDoorstopOwner/$RimworldDoorstopRepo"
}

$doorstopDst = Join-Path $RimWorldPath "Doorstop.dll"
Download-File $doorstopAsset.browser_download_url $doorstopDst
Write-Ok "Installed: $doorstopDst"

# ---------------------------------------------------------------------------
# Write doorstop_config.ini
# ---------------------------------------------------------------------------
Write-Step "Writing doorstop_config.ini"

$iniPath = Join-Path $RimWorldPath "doorstop_config.ini"
$iniContent = @"
[General]
enabled=true
target_assembly=Doorstop.dll
redirect_output_log=false

[Harmony]
harmony_library=$HarmonyPath

[UnityMono]
debug_enabled=true
debug_address=127.0.0.1:56000
debug_suspend=false
"@

Set-Content $iniPath $iniContent -Encoding ASCII
Write-Ok "Written: $iniPath"

# ---------------------------------------------------------------------------
# Backup notice
# ---------------------------------------------------------------------------
Write-Step "Done!"
Write-Host @"

Doorstop has been installed into: $RimWorldPath

Files installed:
  winhttp.dll          (UnityDoorstop proxy — loads Doorstop.dll at startup)
  Doorstop.dll         (Rimworld-Doorstop — hot-reload + Mono debug enabler)
  doorstop_config.ini  (configuration)

To attach a debugger:
  Rider:         Run > Attach to Process > port 56000
  Visual Studio: Debug > Attach to Process > mono-sgen.exe

To verify:
  Launch RimWorld and run:
    uv run puppet.py status
  Should return: {"running": true, ...}

NOTE: The rim-puppet HTTP server works WITHOUT Doorstop.
      Doorstop only adds hot-reload and debugger attachment.
"@ -ForegroundColor White
