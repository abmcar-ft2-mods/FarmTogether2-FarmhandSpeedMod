#requires -Version 7.0
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$plugin = Get-Content -Raw -LiteralPath (Join-Path $root 'src/FarmTogether2.FarmhandSpeedMod/Plugin.cs')
$runtime = Get-Content -Raw -LiteralPath (Join-Path $root 'src/FarmTogether2.FarmhandSpeedMod/RuntimeLogic.cs')
$compatibility = Get-Content -Raw -LiteralPath (Join-Path $root 'src/FarmTogether2.FarmhandSpeedMod/RuntimeCompatibility.cs')
$required = @(
    'SharedWorkThrottleBypass\.SetOwner',
    'SharedOwnerTransaction\.TrySetOwner',
    'BoostWorkRate = Config\.Bind\("Factors", "BoostWorkRate", true',
    'CutIdleTime = Config\.Bind\("Advanced", "CutIdleTime", true',
    'RespectAntiCheatCap = Config\.Bind\("Speed", "RespectAntiCheatCap", false',
    'BypassWorkThrottle = Config\.Bind\("Speed", "BypassWorkThrottle", false',
    'ResolveRequiredPrefix\(typeof\(FarmhandBuilding\), "Tick"',
    'ResolveRequiredPostfix\(\s*typeof\(FarmhandBuilding\),\s*"get_Range"',
    'Harmony\.GetPatchInfo\(patch\.Target\)',
    'candidate\.PatchMethod == patch\.Patch',
    'UnpatchSelfAndVerifyNoOwnedResidue',
    'CountAllOwnedHarmonyPatches\(\)',
    'patchInfo\.ILManipulators',
    'RuntimeCompatibility\.VerifyCurrentGame',
    '_ownsSingleton = true;\s*_unloading = false;',
    'result\.Success && !result\.Active && !result\.Uncertain',
    'ResolveRequiredPrefix\(typeof\(FarmhandBuilding\), "Removed"',
    'ResolveRequiredPostfix\(typeof\(FarmData\), "ClearCurrentFarm"',
    'OwnedComponentRegistration<Plugin, HotkeyBehaviour>',
    'HotkeyBehaviour returnedHotkey = AddComponent<HotkeyBehaviour>\(\)',
    '_hotkeyRegistration\.CompleteCreation\(\s*this,\s*returnedHotkey,',
    'registered\.Pointer == returned\.Pointer',
    'ActiveInstance\.Release\(this\)',
    'RegisterHotkeyBehaviour\(this\)',
    'UnityEngine\.Object\.Destroy\(hotkey\)',
    'UnityEngine\.Object\.Destroy\(component\)',
    'RestoreCurrentNativeIdlePatch\(\)',
    'WorkDurationOwnership\.ShouldScale\(viewIdentity, before\)',
    'WorkDurationOwnership\.Record\(viewIdentity, scaled\)',
    'new NativeObjectIdentity\(viewPointer, view\.GetInstanceID\(\)\)',
    'Plugin\.ResetWorkDurationOwnership\(\)',
    'RequestRuntimeCleanupFromPatch\("FarmhandView\.StartWorking postfix failed"',
    'NoThrowAction\.Invoke',
    'SafeLogWarning'
)

foreach ($pattern in $required) {
    if ($plugin -notmatch $pattern) {
        throw "Missing FarmhandSpeed contract: $pattern"
    }
}

if ($plugin -match 'Player\.SkipWorkThrottle = want;') {
    throw 'Shared work throttle must not be overwritten directly.'
}

if ($plugin -match '_hotkeyBehaviour\s*=\s*AddComponent<HotkeyBehaviour>\(\)') {
    throw 'AddComponent must not assign the returned wrapper before Awake registers the exact native component.'
}

$resolvedBlock = [regex]::Match(
    $plugin,
    'requiredPatches = new List<ResolvedHarmonyPatch>\s*\{(?<body>.*?)\n\s*\};',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
if (-not $resolvedBlock.Success) {
    throw 'Could not find the always-on resolved Harmony patch block.'
}
$resolvedCount = [regex]::Matches(
    $resolvedBlock.Groups['body'].Value,
    'ResolveRequired(?:Prefix|Postfix)\(').Count
if ($resolvedCount -ne 10) {
    throw "Expected 10 always-on pre-resolved Harmony patches, found $resolvedCount."
}
if ($resolvedBlock.Groups['body'].Value -match 'WorkDurationGlobal_Patch') {
    throw 'FarmhandSpeed must not register the global WorkDuration hook in the always-on patch set.'
}
if ($plugin -notmatch '(?s)if \(BoostWorkDurationGlobal\.Value\)\s*\{\s*requiredPatches\.Add\(ResolveRequiredPostfix\(typeof\(GameGlobals\.Game\), "WorkDuration", typeof\(WorkDurationGlobal_Patch\)') {
    throw 'FarmhandSpeed must only register the global WorkDuration hook when its startup opt-in is enabled.'
}

if ($plugin -match 'WorkThrottle_Patch' -or
    $plugin -match 'ResolveRequiredPostfix\(typeof\(Player\), "CheckWorkThrottle"') {
    throw 'The process-global throttle opt-in must not patch Player.CheckWorkThrottle without a farmhand-only caller boundary.'
}

$patchClasses = @(
    'StartWorking_Patch',
    'WorkDurationGlobal_Patch',
    'FarmhandWalk_Patch',
    'MaxEnergy_Patch',
    'IncreaseEnergy_Patch',
    'FarmhandTick_Patch',
    'FarmhandRemoved_Patch',
    'ClearCurrentFarm_Patch',
    'Range_Patch',
    'CutIdle_Patch',
    'WorkCommitDiag_Patch'
)
foreach ($patchClass in $patchClasses) {
    $classPattern = "(?ms)^\s{4}internal static class $patchClass\s*\{(?<body>.*?)(?=^\s{4}(?:internal static|public) class|\z)"
    $classMatch = [regex]::Match($plugin, $classPattern)
    if (-not $classMatch.Success) {
        throw "Missing required patch class $patchClass."
    }
    $gatePattern = 'internal static void (?:Prefix|Postfix)\([^)]*\)\s*\{\s*try\s*\{\s*if \(!RuntimePatchGate\.IsActive\) return;'
    if ($classMatch.Groups['body'].Value -notmatch $gatePattern) {
        throw "Missing try-first runtime gate in $patchClass."
    }
    $failurePattern = 'catch \(Exception error\)\s*\{\s*Plugin\.RequestRuntimeCleanupFromPatch\('
    if ($classMatch.Groups['body'].Value -notmatch $failurePattern) {
        throw "Missing no-throw fail-closed callback boundary in $patchClass."
    }
    if ($classMatch.Groups['body'].Value -match 'Plugin\.Log\.Log') {
        throw "Patch class $patchClass contains direct logging that can escape a callback."
    }
}

$cleanupRuntimeBlock = [regex]::Match(
    $plugin,
    'private CleanupTransactionResult CleanupRuntimeState\(string reason\)(?<body>.*?)\n\s*private CleanupStepResult DisableHotkeyComponent',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
$tickResetIndex = $cleanupRuntimeBlock.Groups['body'].Value.IndexOf(
    'new CleanupStep("reset farmhand tick state", ResetFarmhandTickStateForCleanup)',
    [System.StringComparison]::Ordinal)
$durationResetIndex = $cleanupRuntimeBlock.Groups['body'].Value.IndexOf(
    'new CleanupStep("reset work-duration ownership", ResetWorkDurationOwnershipForCleanup)',
    [System.StringComparison]::Ordinal)
$nativeResetIndex = $cleanupRuntimeBlock.Groups['body'].Value.IndexOf(
    'new CleanupStep("restore native idle patch", RestoreNativeIdlePatchForCleanup)',
    [System.StringComparison]::Ordinal)
if (-not $cleanupRuntimeBlock.Success -or
    $tickResetIndex -lt 0 -or
    $durationResetIndex -le $tickResetIndex -or
    $nativeResetIndex -le $durationResetIndex -or
    $plugin -notmatch 'private static CleanupStepResult ResetWorkDurationOwnershipForCleanup\(\)\s*\{\s*ResetWorkDurationOwnership\(\);') {
    throw 'CleanupRuntimeState must clear duration ownership after tick state and before native or Harmony cleanup.'
}

$cleanupRequestBlock = [regex]::Match(
    $plugin,
    'internal static void RequestRuntimeCleanupFromPatch\(string source, Exception error\)(?<body>.*?)\n\s*private void MarkPendingRuntimeCleanup',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
$cleanupGateIndex = $cleanupRequestBlock.Groups['body'].Value.IndexOf('RuntimePatchGate.SetActive(false);', [System.StringComparison]::Ordinal)
$cleanupMarkIndex = $cleanupRequestBlock.Groups['body'].Value.IndexOf('active.MarkPendingRuntimeCleanup(reason);', [System.StringComparison]::Ordinal)
if (-not $cleanupRequestBlock.Success -or
    $cleanupGateIndex -lt 0 -or
    $cleanupMarkIndex -le $cleanupGateIndex -or
    $cleanupRequestBlock.Groups['body'].Value -notmatch 'NoThrowAction\.Invoke') {
    throw 'Patch callback failures must close the runtime gate before no-throw cleanup registration.'
}

$hotkeyUpdateBlock = [regex]::Match(
    $plugin,
    'private void Update\(\)\s*\{\s*try\s*\{(?<try>.*?)\n\s*\}\s*catch \(Exception error\)\s*\{(?<catch>.*?)\n\s*\}\s*\}\s*\n\s*private void AdjustMultiplier',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
$hotkeyUpdateTry = $hotkeyUpdateBlock.Groups['try'].Value
$hotkeyGateIndex = $hotkeyUpdateTry.IndexOf('if (!RuntimePatchGate.IsActive)', [System.StringComparison]::Ordinal)
$hotkeyDrainIndex = $hotkeyUpdateTry.IndexOf('Plugin.TryDrainPendingRuntimeCleanup();', [System.StringComparison]::Ordinal)
$hotkeyDisabledIndex = $hotkeyUpdateTry.IndexOf('if (_callbackDisabled) return;', [System.StringComparison]::Ordinal)
if (-not $hotkeyUpdateBlock.Success -or
    $hotkeyGateIndex -lt 0 -or
    $hotkeyDrainIndex -le $hotkeyGateIndex -or
    $hotkeyDisabledIndex -le $hotkeyDrainIndex -or
    $hotkeyUpdateBlock.Groups['catch'].Value -notmatch '_callbackDisabled\s*=\s*true;' -or
    $hotkeyUpdateBlock.Groups['catch'].Value -match 'enabled\s*=\s*false;') {
    throw 'Hotkey Update failures must disable only input handling while keeping deferred runtime cleanup reachable.'
}

$debugBlock = [regex]::Match(
    $plugin,
    'internal static void DebugThrottled\(string key, Func<string> messageFactory\)(?<body>.*?)\n\s*internal static void SafeLogInfo',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
if (-not $debugBlock.Success -or
    $debugBlock.Groups['body'].Value -notmatch 'NoThrowAction\.Invoke' -or
    $debugBlock.Groups['body'].Value -notmatch 'lock \(_debugLogLock\)' -or
    $debugBlock.Groups['body'].Value -notmatch 'SafeLogInfo\(message\)') {
    throw 'Debug logging must be synchronized and unable to escape through a game callback.'
}

if ($runtime -notmatch 'internal static class NoThrowAction' -or
    $runtime -notmatch 'action\?\.Invoke\(\);\s*\}\s*catch') {
    throw 'Missing the no-throw diagnostic action boundary.'
}

if ($runtime -notmatch 'NativeIdentityFractionalTickAccumulators' -or
    $runtime -notmatch 'Dictionary<IntPtr, Entry>' -or
    $runtime -notmatch 'internal long Generation \{ get; \}' -or
    $runtime -notmatch 'SingleInstanceGuard<TInstance>' -or
    $runtime -notmatch 'OwnedComponentRegistration<TOwner, TComponent>' -or
    $runtime -notmatch 'WorkDurationOwnershipTracker<TKey>' -or
    $runtime -notmatch 'NativeObjectIdentity' -or
    $runtime -notmatch 'ReturnedDifferentComponent' -or
    $runtime -notmatch 'CleanupTransaction' -or
    $runtime -notmatch 'ProtectionPending' -or
    $runtime -notmatch 'HadExternalDrift') {
    throw 'Missing per-identity or native-state safety contract.'
}

$captureProtection = [regex]::Match(
    $runtime,
    'private void CaptureProtectionState\((?<body>.*?)\n\s*private void RefreshOwnershipAfterWrite',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
if (-not $captureProtection.Success -or
    $captureProtection.Value -notmatch 'if \(!write\.HasOriginalProtection\)\s*return;' -or
    $captureProtection.Value -notmatch 'state\.ProtectionPending = !write\.ProtectionRestored;') {
    throw 'ProtectionPending must only change after original protection is captured.'
}

$acquireIndex = $plugin.IndexOf('ActiveInstance.TryAcquire(this)', [System.StringComparison]::Ordinal)
$firstGateIndex = $plugin.IndexOf('RuntimePatchGate.SetActive(false);', [System.StringComparison]::Ordinal)
$firstConfigIndex = $plugin.IndexOf('Enabled = Config.Bind', [System.StringComparison]::Ordinal)
$creationPermitIndex = $plugin.IndexOf('_hotkeyRegistration.BeginCreation(this)', [System.StringComparison]::Ordinal)
$firstComponentIndex = $plugin.IndexOf('AddComponent<HotkeyBehaviour>()', [System.StringComparison]::Ordinal)
if ($acquireIndex -lt 0 -or $firstGateIndex -lt 0 -or $firstConfigIndex -lt 0 -or
    $creationPermitIndex -lt 0 -or $firstComponentIndex -lt 0 -or
    $acquireIndex -gt $firstGateIndex -or $acquireIndex -gt $firstConfigIndex -or
    $acquireIndex -gt $creationPermitIndex -or $creationPermitIndex -gt $firstComponentIndex) {
    throw 'Singleton ownership must be acquired before static gate, config, or component mutation.'
}

$hotkeyAwakeBlock = [regex]::Match(
    $plugin,
    'private void Awake\(\)\s*\{(?<body>.*?)\n\s*\}',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
if (-not $hotkeyAwakeBlock.Success -or
    $hotkeyAwakeBlock.Groups['body'].Value -notmatch 'Plugin\.RegisterHotkeyBehaviour\(this\)') {
    throw 'HotkeyBehaviour.Awake must hand the exact created instance to the singleton owner.'
}

$hotkeyRegistrationBlock = [regex]::Match(
    $plugin,
    'internal static void RegisterHotkeyBehaviour\(HotkeyBehaviour component\)(?<body>.*?)\n\s*private static void DisableAndDestroyRejectedHotkey',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
if (-not $hotkeyRegistrationBlock.Success -or
    $hotkeyRegistrationBlock.Groups['body'].Value -notmatch 'ActiveInstance\.Current' -or
    $hotkeyRegistrationBlock.Groups['body'].Value -notmatch '_hotkeyRegistration\.TryRegister\(owner, component\)' -or
    $hotkeyRegistrationBlock.Groups['body'].Value -notmatch 'DisableAndDestroyRejectedHotkey\(component\)') {
    throw 'Hotkey registration must accept only the singleton owner creation and destroy rejected components.'
}

$subscriptionBlock = [regex]::Match(
    $plugin,
    'private void SubscribeRuntimeSettingChanges\(\)(?<body>.*?)\n\s*private void UnsubscribeRuntimeSettingChanges',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
$subscriptionStateIndex = $subscriptionBlock.Value.IndexOf('_settingsSubscribed = true;', [System.StringComparison]::Ordinal)
$subscriptionFirstHandlerIndex = $subscriptionBlock.Value.IndexOf('Enabled.SettingChanged +=', [System.StringComparison]::Ordinal)
if (-not $subscriptionBlock.Success -or
    $subscriptionStateIndex -lt 0 -or
    $subscriptionFirstHandlerIndex -lt 0 -or
    $subscriptionStateIndex -gt $subscriptionFirstHandlerIndex) {
    throw 'Partial runtime-setting subscriptions must remain marked for retryable cleanup.'
}

$tickIdentityBlock = [regex]::Match(
    $plugin,
    'internal static void Prefix\(FarmhandBuilding __instance, ref uint ticksPassed\)(?<body>.*?)\n\s*private static bool TryGetIdentity',
    [System.Text.RegularExpressions.RegexOptions]::Singleline)
if (-not $tickIdentityBlock.Success -or
    $tickIdentityBlock.Value -notmatch '(?s)TryGetIdentity\(.*?"ticksPassed remains unchanged".*?\)\) return;\s*uint before = ticksPassed;\s*ticksPassed = TickAccumulators\.Scale' -or
    $tickIdentityBlock.Value -notmatch '_warnedTickIdentityFailure') {
    throw 'Farmhand Tick identity failure must warn and return before ticksPassed is changed.'
}

if ($plugin -match 'ReconcileNativeIdlePatch\(false, "plugin unload"\)' -or
    $plugin -notmatch 'if \(!_ownsSingleton \|\| !ActiveInstance\.IsOwner\(this\)\)\s*return true;') {
    throw 'Unload must be owner-gated and independent of unbound config entries.'
}

if ($compatibility -notmatch 'SupportedSteamBuild = "26706497"' -or
    $compatibility -notmatch '59e12cfc960591d0636584f77d2d3befa14f26a394628a16f8b117f186fa2df5' -or
    $compatibility -notmatch '74c9138f2a21928f0ebb20eb61fc3ea9bb7b7e5a70867af0e58cbd970294788c') {
    throw 'Missing verified Steam build 26706497 binary fingerprints.'
}

$fingerprintBranch = [regex]::Match(
    $plugin,
    'if \(!compatibility\.IsCompatible\)\s*\{(?<body>[\s\S]*?)\n\s*\}\s*else',
    [System.Text.RegularExpressions.RegexOptions]::CultureInvariant)
if (-not $fingerprintBranch.Success -or
    $fingerprintBranch.Groups['body'].Value -notmatch 'Log\.LogWarning' -or
    $fingerprintBranch.Groups['body'].Value -match '\breturn;|CleanupAfterLoadFailure') {
    throw 'Runtime fingerprint mismatch must warn without disabling FarmhandSpeed.'
}

Write-Output '[farmhandspeed-regression-guards] OK'
