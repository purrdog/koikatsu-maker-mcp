<#
.SYNOPSIS
    Launches a dedicated opt-in Koikatu.exe session for koikatsu-maker MCP.
    Does NOT touch or kill any other running Koikatu / CharaStudio instances.
#>
[CmdletBinding()]
param(
    [string]$GameRoot = "",
    [switch]$Wait
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameRoot) -and -not [string]::IsNullOrWhiteSpace($env:KOIKATSU_GAME_ROOT)) {
    $GameRoot = $env:KOIKATSU_GAME_ROOT.Trim()
}

$exePath = Join-Path $GameRoot "Koikatu.exe"
if ([string]::IsNullOrWhiteSpace($GameRoot) -or -not (Test-Path -LiteralPath $exePath)) {
    throw "Koikatu.exe not found at '$exePath'. Pass -GameRoot '<Koikatsu root>' or set KOIKATSU_GAME_ROOT."
}

$pluginDll = Join-Path $GameRoot "BepInEx\plugins\KoikatsuMakerBridge\KoikatsuMakerBridge.dll"
if (-not (Test-Path -LiteralPath $pluginDll)) {
    throw "KoikatsuMakerBridge.dll is not installed at '$pluginDll'. Run mcp_server/install_bridge.ps1 first."
}

$sessionsRoot = Join-Path $env:LOCALAPPDATA "KoikatsuMakerMCP\sessions"
New-Item -ItemType Directory -Path $sessionsRoot -Force | Out-Null

$bytes = New-Object byte[] 16
[System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
$sessionId = ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()

$sessionDir = Join-Path $sessionsRoot $sessionId
New-Item -ItemType Directory -Path $sessionDir -Force | Out-Null

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exePath
$psi.WorkingDirectory = $GameRoot
$psi.UseShellExecute = $false
$psi.EnvironmentVariables["KOIKATSU_MAKER_MCP_SESSION_DIR"] = $sessionDir
$psi.EnvironmentVariables["KOIKATSU_MAKER_MCP_SESSION_ID"] = $sessionId

$proc = [System.Diagnostics.Process]::Start($psi)

$activeMeta = @{
    session_id  = $sessionId
    session_dir = $sessionDir
    pid         = $proc.Id
    created_utc = [DateTime]::UtcNow.ToString("o")
} | ConvertTo-Json -Compress

$activePath = Join-Path $sessionsRoot "active.json"
$tmpPath = "$activePath.$sessionId.tmp"
[System.IO.File]::WriteAllText($tmpPath, $activeMeta, (New-Object System.Text.UTF8Encoding($false)))
Move-Item -LiteralPath $tmpPath -Destination $activePath -Force

Write-Host "Launched opt-in Koikatu session."
Write-Host "  PID        : $($proc.Id)"
Write-Host "  Session ID : $sessionId"
Write-Host "  Session Dir: $sessionDir"
Write-Host "Enter Character Maker in Koikatu.exe, then query maker_status / character_state / render_preview."

if ($Wait) {
    Write-Host "Waiting for Koikatu.exe (PID $($proc.Id)) to exit..."
    $proc.WaitForExit()
    Write-Host "Koikatu.exe exited with code $($proc.ExitCode)."
}
