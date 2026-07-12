#requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$plugin = Get-Content -Raw -LiteralPath (Join-Path $root 'src/FarmTogether2.FarmhandSpeedMod/Plugin.cs')
$required = @(
    'SharedWorkThrottleBypass\.SetOwner',
    'BoostWorkRate = Config\.Bind\("Factors", "BoostWorkRate", true',
    'CutIdleTime = Config\.Bind\("Advanced", "CutIdleTime", true',
    'RespectAntiCheatCap = Config\.Bind\("Speed", "RespectAntiCheatCap", false',
    'PatchPrefix\(typeof\(FarmhandBuilding\), "Tick"',
    'PatchPostfix\(typeof\(FarmhandBuilding\), "get_Range"'
)

foreach ($pattern in $required) {
    if ($plugin -notmatch $pattern) {
        throw "Missing FarmhandSpeed contract: $pattern"
    }
}

if ($plugin -match 'Player\.SkipWorkThrottle = want;') {
    throw 'Shared work throttle must not be overwritten directly.'
}

Write-Output '[farmhandspeed-regression-guards] OK'
