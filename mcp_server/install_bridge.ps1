[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$GameRoot = "",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameRoot) -and -not [string]::IsNullOrWhiteSpace($env:KOIKATSU_GAME_ROOT)) {
    $GameRoot = $env:KOIKATSU_GAME_ROOT.Trim()
}

if ([string]::IsNullOrWhiteSpace($GameRoot) -or -not (Test-Path -LiteralPath (Join-Path $GameRoot "BepInEx\plugins"))) {
    throw "Koikatsu GameRoot not found. Pass -GameRoot '<Koikatsu root>' or set KOIKATSU_GAME_ROOT."
}

$repoRoot = Split-Path -Path $PSScriptRoot -Parent
$sourceDll = Join-Path $repoRoot "bridge\bin\$Configuration\KoikatsuMakerBridge.dll"
if (-not (Test-Path -LiteralPath $sourceDll)) {
    throw "Built plugin not found at $sourceDll. Run bridge/build.ps1 first."
}

$targetDir = Join-Path $GameRoot "BepInEx\plugins\KoikatsuMakerBridge"
$targetDll = Join-Path $targetDir "KoikatsuMakerBridge.dll"

if ($PSCmdlet.ShouldProcess($targetDll, "Install KoikatsuMakerBridge.dll into dedicated plugin subfolder")) {
    New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    Copy-Item -LiteralPath $sourceDll -Destination $targetDll -Force
    Write-Host "Installed: $targetDll"
}
