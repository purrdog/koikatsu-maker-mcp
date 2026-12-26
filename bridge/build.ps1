[CmdletBinding()]
param(
    [string]$GameRoot = "",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameRoot) -and -not [string]::IsNullOrWhiteSpace($env:KOIKATSU_GAME_ROOT)) {
    $GameRoot = $env:KOIKATSU_GAME_ROOT.Trim()
}

if ([string]::IsNullOrWhiteSpace($GameRoot) -or -not (Test-Path -LiteralPath (Join-Path $GameRoot "BepInEx\core\BepInEx.dll"))) {
    throw "Koikatsu GameRoot not found. Pass -GameRoot '<Koikatsu root>' or set the KOIKATSU_GAME_ROOT environment variable."
}

$csproj = Join-Path $PSScriptRoot "KoikatsuMakerBridge.csproj"
Write-Host "Building KoikatsuMakerBridge ($Configuration) against GameRoot: $GameRoot"
& dotnet build $csproj -c $Configuration "-p:GameRoot=$GameRoot"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$dll = Join-Path $PSScriptRoot "bin\$Configuration\KoikatsuMakerBridge.dll"
Write-Host "Built: $dll"
