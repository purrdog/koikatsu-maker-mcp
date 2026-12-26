[CmdletBinding()]
param(
    [string]$GameRoot = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameRoot) -and -not [string]::IsNullOrWhiteSpace($env:KOIKATSU_GAME_ROOT)) {
    $GameRoot = $env:KOIKATSU_GAME_ROOT.Trim()
}

if ([string]::IsNullOrWhiteSpace($GameRoot) -or -not (Test-Path -LiteralPath (Join-Path $GameRoot "Koikatu_Data\Managed\UnityEngine.dll"))) {
    throw "Koikatsu GameRoot not found. Pass -GameRoot '<Koikatsu root>' or set KOIKATSU_GAME_ROOT."
}

[void][Reflection.Assembly]::LoadFrom((Join-Path $GameRoot "Koikatu_Data\Managed\UnityEngine.dll"))
[void][Reflection.Assembly]::LoadFrom((Join-Path $GameRoot "Koikatu_Data\Managed\Assembly-CSharp.dll"))
$dll = [Reflection.Assembly]::LoadFrom((Join-Path $PSScriptRoot "bin\Release\KoikatsuMakerBridge.dll"))
$hit = $dll.GetType("KoikatsuMakerBridge.SurfaceSnap").GetMethod("Hit", [Reflection.BindingFlags]"Static,NonPublic")
$abc = @([UnityEngine.Vector3]::new(-1, -1, 0), [UnityEngine.Vector3]::new(1, -1, 0), [UnityEngine.Vector3]::new(0, 1, 0))

function check($x, $z, $limit, $order, $expected) {
    [object[]]$values = @([UnityEngine.Vector3]::new($x, 0, $z), [UnityEngine.Vector3]::new(0, 0, -1), $abc[$order[0]], $abc[$order[1]], $abc[$order[2]], [single]$limit, [UnityEngine.Vector3]::zero)
    $actual = $hit.Invoke($null, $values)
    if ($actual -ne $expected -or ($expected -and ($values[5] -ne $z -or $values[6].z -ne 1))) {
        throw "Unexpected hit"
    }
}

check 0 1 2 @(0, 1, 2) $true
check 0 1 2 @(2, 1, 0) $true
check 0 1 0.5 @(0, 1, 2) $false
check 0 -1 2 @(0, 1, 2) $false
check 2 1 2 @(0, 1, 2) $false
check 0 1 2 @(0, 1, 1) $false
Write-Host "PASS ray geometry x6"
