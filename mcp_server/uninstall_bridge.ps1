[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$GameRoot = "",
    [switch]$KeepSessions
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameRoot) -and -not [string]::IsNullOrWhiteSpace($env:KOIKATSU_GAME_ROOT)) {
    $GameRoot = $env:KOIKATSU_GAME_ROOT.Trim()
}

if (-not [string]::IsNullOrWhiteSpace($GameRoot)) {
    $targetDir = Join-Path $GameRoot "BepInEx\plugins\KoikatsuMakerBridge"
    if (Test-Path -LiteralPath $targetDir) {
        if ($PSCmdlet.ShouldProcess($targetDir, "Remove KoikatsuMakerBridge plugin subfolder")) {
            Remove-Item -LiteralPath $targetDir -Recurse -Force
            Write-Host "Removed plugin folder: $targetDir"
        }
    } else {
        Write-Host "Plugin folder already absent: $targetDir"
    }
}

if (-not $KeepSessions) {
    $sessionsRoot = Join-Path $env:LOCALAPPDATA "KoikatsuMakerMCP\sessions"
    if (Test-Path -LiteralPath $sessionsRoot) {
        if ($PSCmdlet.ShouldProcess($sessionsRoot, "Remove Koikatsu Maker MCP session files")) {
            Remove-Item -LiteralPath $sessionsRoot -Recurse -Force
            Write-Host "Removed session directory: $sessionsRoot"
        }
    } else {
        Write-Host "Session directory already absent: $sessionsRoot"
    }
}
