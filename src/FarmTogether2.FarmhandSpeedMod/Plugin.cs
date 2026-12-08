using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;            // IL2CPP flavor: BasePlugin (NOT BaseUnityPlugin)
using HarmonyLib;                      // HarmonyX, transitive via the BepInEx NuGet package
using Logic;                           // Player, WorkType, WorkFlags, FarmTileId, FailedAction
using Logic.Farm;                      // FarmData (authoritative farmhand work commit)
using Logic.Farm.Buildings;            // FarmhandBuilding (the placed auto-worker)
using Milkstone.Utils;                 // Int2 (work-area dimensions)
using UnityEngine;                     // KeyCode / Input / OnGUI / Time — from BepInEx/interop
using View.Farmhands;                  // FarmhandView, LocalFarmhandView

// FarmTogether2.FarmhandSpeedMod — speed up FARMHANDS (the placed auto-worker NPCs).
// ------------------------------------------------------------------------------------
// Distinct from FarmTogether2.QoLMod, which speeds the PLAYER's tractor. This mod never
// touches GameGlobals.Game.TractorWorkSpeed / TractorWorkInterval.
//
// Verified hook points (dump/dump.cs):
//   * View.Farmhands.FarmhandView.StartWorking(FarmTileId)            (36969, protected) —
//     PRIMARY, farmhand-only: divide the per-tile work time. After it runs, the instance
//     fields workDuration (0x84, 36864) + workAnimationDuration (0x88, 36865) hold this
//     tile's durations; we shrink BOTH by the same factor so the animation stays in sync.
//   * GameGlobals.Game.WorkDuration(..., bool usingVehicle, out float animationDuration)
//     (3708) — OPTIONAL shared fallback: the patch handles every call with
//     usingVehicle=false; it does not identify or restrict the caller.
//   * LocalFarmhandView.UpdateGoingToTile(float speed) —
//     scales the movement method's speed argument; conservative mode caps it at NpcSpeedMax.
//   * FarmhandBuilding.get_MaxEnergy()                                (75748, private uint) +
//     FarmhandBuilding.IncreaseEnergy(uint)                           (75817, public)       —
//     longer uptime so faster workers don't idle on empty energy sooner.
//   * FarmhandBuilding.get_Range()                                    (75760, Int2)         —
//     widen one worker's work area (more tiles per dispatch).
//   * LocalFarmhandView IdleTime/IdleTime_AfterWork/TeleportDistance  (37038/37037/37036)   —
//     inlined consts; need RVA float patches (Layer 3, off + needs RVAs).
//   * FarmData.TryPerformFarmhandWork(FarmTileId, FarmhandBuilding) —
//     diagnostic-only hook that counts successful return values when DebugLog is enabled.
//
// Player.WorkSpeedThrottle limits rapid work calls. BypassWorkThrottle is an explicit opt-in:
// when RespectAntiCheatCap=false, shared ownership keeps the process-wide Player.SkipWorkThrottle
// enabled while any compatible local mod still needs it. Conservative mode disables that ownership
// and work-tick acceleration, while applying the configured movement, energy, and range caps below.
// Hotkeys (rebindable): F9 toggle, ']' faster, '[' slower.

namespace FarmTogether2.FarmhandSpeedMod
{
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    public class Plugin : BasePlugin
    {
        private static readonly SingleInstanceGuard<Plugin> ActiveInstance = new SingleInstanceGuard<Plugin>();
        internal static new ManualLogSource Log = null!;

        // --- General ---
        internal static ConfigEntry<bool> Enabled = null!;
        internal static ConfigEntry<bool> ShowTogglePopup = null!;
        // --- Hotkeys ---
        internal static ConfigEntry<KeyCode> ToggleKey = null!;
        internal static ConfigEntry<KeyCode> SpeedUpKey = null!;
        internal static ConfigEntry<KeyCode> SpeedDownKey = null!;
        internal static ConfigEntry<float> MultiplierStep = null!;
        // --- Speed ---
        internal static ConfigEntry<float> SpeedMultiplier = null!;
        internal static ConfigEntry<bool> RespectAntiCheatCap = null!;
        internal static ConfigEntry<bool> BypassWorkThrottle = null!;
        // --- Factors ---
        internal static ConfigEntry<bool> BoostWorkRate = null!;            // per-building Tick input multiplier
        internal static ConfigEntry<bool> BoostWorkDuration = null!;        // view-only: keeps animation in sync
        internal static ConfigEntry<bool> BoostWorkDurationGlobal = null!;  // shared fallback for all non-vehicle calls
        internal static ConfigEntry<bool> BoostMovement = null!;
        internal static ConfigEntry<bool> BoostEnergy = null!;
        internal static ConfigEntry<bool> BoostRange = null!;
        internal static ConfigEntry<int> MaxWorkRange = null!;
        // --- Advanced (Layer 3, RVA float patches) ---
        internal static ConfigEntry<bool> CutIdleTime = null!;
        internal static ConfigEntry<string> IdleTimeRva = null!;
        internal static ConfigEntry<string> IdleTimeAfterWorkRva = null!;
        internal static ConfigEntry<string> TeleportDistanceRva = null!;
        internal static ConfigEntry<float> IdleTimeValue = null!;
        internal static ConfigEntry<float> IdleTimeAfterWorkValue = null!;
        internal static ConfigEntry<float> TeleportDistanceValue = null!;
        // --- Debug ---
        internal static ConfigEntry<bool> DebugLog = null!;

        // Verified caps (dump/dump.cs). Used only when RespectAntiCheatCap is true (or as floors).
        internal const float NpcSpeedMax = 1.9499999f;         // GameGlobals.Game.NpcSpeedMax (4011)
        internal const uint Farmhand_MaxEnergy = 14400u;      // GameGlobals.Game.Farmhand_MaxEnergy (3589)
        internal const int Farmhand_MaxRange = 18;           // GameGlobals.Game.Farmhand_MaxRange (3597)
        internal const int PermissionsBuilding_MaxRange = 36;// GameGlobals.Game.PermissionsBuilding_MaxRange (3588)
        internal const float MinWorkDuration = 0.02f;          // never drive a tile's work time to ~0

        // Vanilla const values the RVA idle-cut patch expects to overwrite (dump 37036-37038).
        internal const float Vanilla_IdleTime = 1.0f;
        internal const float Vanilla_IdleTime_AfterWork = 0.1f;
        internal const float Vanilla_TeleportDistance = 15.0f;

        internal const float MinMultiplier = 1.0f;
        internal const float MaxMultiplier = 10.0f;

        private const uint PageExecuteReadWrite = 0x40;

        private readonly Harmony _harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);
        private readonly ManagedPatchLifecycle _patchLifecycle = new ManagedPatchLifecycle();
        private readonly RuntimeFailureLatch _runtimeFailure = new RuntimeFailureLatch();
        private readonly OwnedComponentRegistration<Plugin, HotkeyBehaviour> _hotkeyRegistration =
            new OwnedComponentRegistration<Plugin, HotkeyBehaviour>();
        private readonly object _runtimeStateLock = new object();
        private bool _ownsSingleton;
        private bool _managedPatchAttempted;
        private bool _settingsSubscribed;
        private bool _runtimeStateReady;
        private bool _unloading;
        private bool _hotkeyDisabledForCleanup;
        private ResolvedHarmonyPatch[]? _resolvedPatches;
        private NativeFloatPatchSet? _nativeIdlePatchSet;
        private string? _nativeIdlePatchKey;

        // Lazily resolved farmhand work-duration members (property or field on the interop type).
        private static FloatMember? _workDurationMember;
        private static FloatMember? _workAnimDurationMember;
        private static readonly WorkDurationOwnershipTracker<NativeObjectIdentity> WorkDurationOwnership =
            new WorkDurationOwnershipTracker<NativeObjectIdentity>();
        private static int _warnedWorkDuration;

        // FarmhandView.lastStateChangeTime (0x70) — backdated to collapse the idle dwell between tiles.
        private static FloatMember? _lastStateChangeMember;
        private static int _warnedIdleCut;

        public override void Load()
        {
            ManualLogSource instanceLog = base.Log;
            SingleInstanceAcquireResult acquisition = ActiveInstance.TryAcquire(this);
            if (acquisition != SingleInstanceAcquireResult.Acquired)
            {
                instanceLog.LogError(
                    acquisition == SingleInstanceAcquireResult.AlreadyOwnedByCaller
                        ? "[farmhand] Duplicate Load call on the active plugin instance was ignored."
                        : "[farmhand] A second plugin instance tried to load while another instance was active; it was ignored.");
                return;
            }

            _ownsSingleton = true;
            _unloading = false;
            Log = instanceLog;
            RuntimePatchGate.SetActive(false);

            try
            {
                try
                {
                    RuntimeCompatibilityResult compatibility = RuntimeCompatibility.VerifyCurrentGame(
                        Paths.GameRootPath,
                        Paths.GameDataPath);
                    if (!compatibility.IsCompatible)
                    {
                        Log.LogWarning(
                            $"[farmhand] Runtime fingerprint diagnostic: {compatibility.Message}. " +
                            $"Expected Steam build {RuntimeCompatibility.SupportedSteamBuild}; continuing with API-level activation.");
                    }
                    else
                    {
                        Log.LogInfo($"[farmhand] Runtime compatibility check passed: {compatibility.Message}.");
                    }
                }
                catch (Exception failure)
                {
                    Log.LogWarning(
                        $"[farmhand] Runtime fingerprint diagnostic was unavailable: " +
                        $"{failure.GetType().Name}: {failure.Message}. Continuing with API-level activation.");
                }

                Enabled = Config.Bind("General", "Enabled", true,
                    "Master switch for the farmhand speed boost. Toggled in-game with ToggleKey.");
                ShowTogglePopup = Config.Bind("General", "ShowTogglePopup", true,
                    "Briefly show an on-screen message when you press a hotkey.");

                ToggleKey = Config.Bind("Hotkeys", "ToggleKey", KeyCode.F9,
                    "Turn the farmhand boost on/off while playing.");
                SpeedUpKey = Config.Bind("Hotkeys", "SpeedUpKey", KeyCode.RightBracket,
                    "Raise the speed multiplier by MultiplierStep (default ']').");
                SpeedDownKey = Config.Bind("Hotkeys", "SpeedDownKey", KeyCode.LeftBracket,
                    "Lower the speed multiplier by MultiplierStep (default '[').");
                MultiplierStep = Config.Bind("Hotkeys", "MultiplierStep", 0.5f,
                    "How much each SpeedUp/SpeedDown press changes the multiplier.");

                SpeedMultiplier = Config.Bind("Speed", "SpeedMultiplier", 4.0f,
                    $"How much faster farmhands work/move. Work durations are divided by this; movement multiplied. " +
                    $"In-game adjustable (clamped {MinMultiplier}..{MaxMultiplier}).");
                RespectAntiCheatCap = Config.Bind("Speed", "RespectAntiCheatCap", false,
                    "TRUE = stop work-tick/idle/RVA/throttle changes and cap movement, energy, and range. " +
                    "Work-duration scaling remains controlled by its own settings. FALSE = full configured effect.");
                BypassWorkThrottle = Config.Bind("Speed", "BypassWorkThrottle", false,
                    "EXPLICIT GLOBAL OPT-IN: set process-wide Player.SkipWorkThrottle. This can affect every " +
                    "player in this game process, not only farmhands. Only applied when RespectAntiCheatCap is FALSE.");

                BoostWorkRate = Config.Bind("Factors", "BoostWorkRate", true,
                    "Multiply ticksPassed for each FarmhandBuilding.Tick call. This advances the building's " +
                    "tick-based work and energy accounting faster; total throughput still depends on work availability " +
                    "and throttle policy. Disabled in conservative mode.");
                BoostWorkDuration = Config.Bind("Factors", "BoostWorkDuration", true,
                    "VISUAL SYNC: shorten each tile's work animation by hooking FarmhandView.StartWorking " +
                    "(scales workDuration + workAnimationDuration together) so the view keeps up with BoostWorkRate.");
                BoostWorkDurationGlobal = Config.Bind("Factors", "BoostWorkDurationGlobal", false,
                    "FALLBACK: hook GameGlobals.Game.WorkDuration directly. Applies to every call where " +
                    "usingVehicle=false, so it is not limited to farmhands or the local player. The low-level " +
                    "hook is only registered at startup, so changing this setting requires a game restart.");
                BoostMovement = Config.Bind("Factors", "BoostMovement", true,
                    "Scale the speed argument passed to LocalFarmhandView.UpdateGoingToTile.");
                BoostEnergy = Config.Bind("Factors", "BoostEnergy", false,
                    "Raise per-farmhand energy ceiling + refill amount so faster workers stay up longer " +
                    "(FarmhandBuilding.get_MaxEnergy + IncreaseEnergy). Conservative mode does not increase " +
                    "either value and caps the reported maximum energy.");
                BoostRange = Config.Bind("Factors", "BoostRange", false,
                    "Widen each farmhand's work area so one worker covers more tiles (FarmhandBuilding.get_Range).");
                MaxWorkRange = Config.Bind("Factors", "MaxWorkRange", 18,
                    $"Target work-area size per dimension when BoostRange is on. Expand toward this target, then " +
                    $"enforce the active cap: {PermissionsBuilding_MaxRange} normally or {Farmhand_MaxRange} in conservative mode.");

                CutIdleTime = Config.Bind("Advanced", "CutIdleTime", true,
                    "Collapse the ~1s idle pause a farmhand takes between tiles (the biggest real-world throughput " +
                    "limiter — without this the per-tile speed boost barely shows). Done reliably via a Harmony patch " +
                    "on LocalFarmhandView.UpdateIdle (backdates the state timer). Off in conservative mode. " +
                    "The RVA fields below are an optional, advanced extra and stay no-op unless you set them.");
                IdleTimeRva = Config.Bind("Advanced", "IdleTimeRva", "",
                    "GameAssembly.dll RVA (hex, e.g. 0x1A49614) of the inlined LocalFarmhandView.IdleTime float (vanilla 1.0). Empty = skip.");
                IdleTimeAfterWorkRva = Config.Bind("Advanced", "IdleTimeAfterWorkRva", "",
                    "RVA of the inlined IdleTime_AfterWork float (vanilla 0.1). Empty = skip.");
                TeleportDistanceRva = Config.Bind("Advanced", "TeleportDistanceRva", "",
                    "RVA of the inlined TeleportDistance float (vanilla 15.0). Empty = skip.");
                IdleTimeValue = Config.Bind("Advanced", "IdleTimeValue", 0.05f,
                    "Replacement for IdleTime (vanilla 1.0). Lower = farmhand seeks the next tile sooner.");
                IdleTimeAfterWorkValue = Config.Bind("Advanced", "IdleTimeAfterWorkValue", 0.0f,
                    "Replacement for IdleTime_AfterWork (vanilla 0.1).");
                TeleportDistanceValue = Config.Bind("Advanced", "TeleportDistanceValue", 3.0f,
                    "Replacement for TeleportDistance (vanilla 15.0). Lower = farmhand teleports to more tiles instead of walking.");

                DebugLog = Config.Bind("Debug", "DebugLog", false,
                    "Log throttled patch activity and successful TryPerformFarmhandWork return counts. " +
                    "The counter is diagnostic evidence, not a standalone throughput measurement.");

                SpeedMultiplier.Value = ClampMultiplier(SpeedMultiplier.Value);

                if (!_hotkeyRegistration.BeginCreation(this))
                    throw new InvalidOperationException("A hotkey component already exists or is being created.");

                try
                {
                    HotkeyBehaviour returnedHotkey = AddComponent<HotkeyBehaviour>();
                    OwnedComponentCompletionResult completion =
                        _hotkeyRegistration.CompleteCreation(
                            this,
                            returnedHotkey,
                            static (registered, returned) =>
                                registered.Pointer != IntPtr.Zero &&
                                registered.Pointer == returned.Pointer);
                    HotkeyBehaviour? registeredHotkey = _hotkeyRegistration.Current;
                    if (completion != OwnedComponentCompletionResult.Completed ||
                        ReferenceEquals(registeredHotkey, null) ||
                        !_hotkeyDisabledForCleanup)
                    {
                        DisableAndDestroyRejectedHotkey(returnedHotkey);
                        throw new InvalidOperationException(
                            $"Hotkey component creation was not registered exactly by Awake: {completion}.");
                    }
                }
                catch
                {
                    _hotkeyRegistration.CancelCreation(this);
                    throw;
                }

                _managedPatchAttempted = true;
                ManagedPatchResult patchResult = PatchGameplayAtomically();
                if (!patchResult.Success)
                {
                    Log.LogError($"[farmhand] Required Harmony patch set failed; plugin is inactive: {patchResult.Message}");
                    CleanupAfterLoadFailure("required Harmony patch transaction failed");
                    return;
                }

                SubscribeRuntimeSettingChanges();
                _runtimeStateReady = true;
                ReconcileRuntimeState("initial load");
                if (_unloading || !_patchLifecycle.IsReady || !RuntimePatchGate.IsActive)
                {
                    CleanupAfterLoadFailure("initial runtime-state reconciliation did not reach an active state");
                    return;
                }

                HotkeyBehaviour? activeHotkey = _hotkeyRegistration.Current;
                if (ReferenceEquals(activeHotkey, null) || activeHotkey == null)
                    throw new InvalidOperationException("The registered hotkey component disappeared before activation.");

                activeHotkey.enabled = true;
                _hotkeyDisabledForCleanup = false;
                Log.LogInfo($"Plugin {MyPluginInfo.PLUGIN_NAME} v{MyPluginInfo.PLUGIN_VERSION} ({MyPluginInfo.PLUGIN_GUID}) is loaded!");
                Log.LogInfo($"Patches applied. Farmhand x{SpeedMultiplier.Value}, " +
                            $"cap={(RespectAntiCheatCap.Value ? "ON" : "OFF")}, " +
                            $"work={(BoostWorkDuration.Value ? "view" : "-")}{(BoostWorkDurationGlobal.Value ? "+global" : "")}, " +
                            $"move={BoostMovement.Value}, energy={BoostEnergy.Value}, range={BoostRange.Value}, " +
                            $"idleCut={CutIdleTime.Value}, throttleBypass={BypassWorkThrottle.Value}. " +
                            $"Keys: Toggle={ToggleKey.Value}, Up={SpeedUpKey.Value}, Down={SpeedDownKey.Value}. " +
                            $"Currently {(Enabled.Value ? "ON" : "OFF")}.");
            }
            catch (Exception error)
            {
                Log.LogError($"[farmhand] Load failed; the plugin is being cleaned up: {error}");
                CleanupAfterLoadFailure($"load threw {error.GetType().Name}");
            }
        }

        public override bool Unload()
        {
            if (!_ownsSingleton || !ActiveInstance.IsOwner(this))
                return true;

            CleanupTransactionResult cleanup = CleanupRuntimeState("plugin unload");
            if (!cleanup.Success)
            {
                Log.LogError($"[farmhand] Plugin unload remains incomplete and can be retried: {cleanup.Message}");
                return false;
            }

            if (!ActiveInstance.Release(this))
            {
                Log.LogError("[farmhand] Runtime cleanup completed, but singleton ownership could not be released.");
                return false;
            }

            _ownsSingleton = false;
            return true;
        }

        private void CleanupAfterLoadFailure(string reason)
        {
            CleanupTransactionResult cleanup = CleanupRuntimeState(reason);
            if (!cleanup.Success)
            {
                Log.LogError($"[farmhand] Load cleanup remains incomplete and can be retried during unload: {cleanup.Message}");
                return;
            }

            if (!ActiveInstance.Release(this))
            {
                Log.LogError(
                    "[farmhand] Load cleanup completed, but singleton ownership could not be released; " +
                    "unload can retry the release.");
                return;
            }

            _ownsSingleton = false;
        }

        private CleanupTransactionResult CleanupRuntimeState(string reason)
        {
            lock (_runtimeStateLock)
            {
                _runtimeStateReady = false;
                _unloading = true;
                RuntimePatchGate.SetActive(false);

                CleanupTransactionResult cleanup = CleanupTransaction.Run(
                    new CleanupStep("disable hotkey component", DisableHotkeyComponent),
                    new CleanupStep("unsubscribe runtime settings", UnsubscribeRuntimeSettingChangesForCleanup),
                    new CleanupStep("reset farmhand tick state", ResetFarmhandTickStateForCleanup),
                    new CleanupStep("reset work-duration ownership", ResetWorkDurationOwnershipForCleanup),
                    new CleanupStep("restore native idle patch", RestoreNativeIdlePatchForCleanup),
                    new CleanupStep("deactivate managed patches", DeactivateManagedPatchesForCleanup),
                    new CleanupStep("destroy hotkey component", DestroyHotkeyComponent));

                if (cleanup.Success)
                    _runtimeFailure.Clear();
                else
                    _runtimeFailure.Mark($"{reason}: {cleanup.Message}");

                return cleanup;
            }
        }

        private CleanupStepResult DisableHotkeyComponent()
        {
            HotkeyBehaviour? hotkey = _hotkeyRegistration.Current;
            if (ReferenceEquals(hotkey, null) || hotkey == null)
            {
                if (!ReferenceEquals(hotkey, null) && !_hotkeyRegistration.TryClear(this, hotkey))
                    return CleanupStepResult.Failed("The destroyed hotkey component was not owned by this plugin instance.");

                _hotkeyDisabledForCleanup = true;
                return CleanupStepResult.Completed("No live hotkey component remains.");
            }

            hotkey.enabled = false;
            _hotkeyDisabledForCleanup = true;
            return CleanupStepResult.Completed("The hotkey component is disabled.");
        }

        private CleanupStepResult UnsubscribeRuntimeSettingChangesForCleanup()
        {
            if (!_settingsSubscribed)
                return CleanupStepResult.Completed("Runtime setting handlers are not subscribed.");

            UnsubscribeRuntimeSettingChanges();
            return CleanupStepResult.Completed("Runtime setting handlers were removed.");
        }

        private static CleanupStepResult ResetFarmhandTickStateForCleanup()
        {
            FarmhandTick_Patch.ResetAccumulator();
            return CleanupStepResult.Completed("Farmhand tick identity state was cleared.");
        }

        private static CleanupStepResult ResetWorkDurationOwnershipForCleanup()
        {
            ResetWorkDurationOwnership();
            return CleanupStepResult.Completed("Farmhand work-duration ownership was cleared.");
        }

        private CleanupStepResult RestoreNativeIdlePatchForCleanup()
        {
            NativeFloatPatchResult result = RestoreCurrentNativeIdlePatch();
            return result.Success && !result.Active && !result.Uncertain
                ? CleanupStepResult.Completed(result.Message)
                : CleanupStepResult.Failed(result.Message);
        }

        private CleanupStepResult DeactivateManagedPatchesForCleanup()
        {
            if (!_managedPatchAttempted)
                return CleanupStepResult.Completed("No managed patch transaction was attempted.");

            ManagedPatchResult result = DeactivateGameplayPatches();
            if (!result.Success) return CleanupStepResult.Failed(result.Message);

            _managedPatchAttempted = false;
            return CleanupStepResult.Completed(result.Message);
        }

        private CleanupStepResult DestroyHotkeyComponent()
        {
            HotkeyBehaviour? hotkey = _hotkeyRegistration.Current;
            if (ReferenceEquals(hotkey, null) || hotkey == null)
            {
                if (!ReferenceEquals(hotkey, null) && !_hotkeyRegistration.TryClear(this, hotkey))
                    return CleanupStepResult.Failed("The destroyed hotkey component was not owned by this plugin instance.");

                _hotkeyDisabledForCleanup = true;
                return CleanupStepResult.Completed("No live hotkey component remains.");
            }

            UnityEngine.Object.Destroy(hotkey);
            if (!_hotkeyDisabledForCleanup)
            {
                return CleanupStepResult.Failed(
                    "Destroy was requested, but disabling the component failed; retain the handle until destruction is observable.");
            }

            if (!_hotkeyRegistration.TryClear(this, hotkey))
                return CleanupStepResult.Failed("The destroyed hotkey component was not owned by this plugin instance.");

            return CleanupStepResult.Completed("The disabled hotkey component was scheduled for destruction.");
        }

        internal static void RegisterHotkeyBehaviour(HotkeyBehaviour component)
        {
            if (ReferenceEquals(component, null)) throw new ArgumentNullException(nameof(component));

            Plugin? owner = ActiveInstance.Current;
            if (ReferenceEquals(owner, null) ||
                !owner._ownsSingleton ||
                owner._unloading ||
                !ActiveInstance.IsOwner(owner))
            {
                DisableAndDestroyRejectedHotkey(component);
                return;
            }

            OwnedComponentRegistrationResult registration =
                owner._hotkeyRegistration.TryRegister(owner, component);
            if (registration != OwnedComponentRegistrationResult.Registered &&
                registration != OwnedComponentRegistrationResult.AlreadyRegistered)
            {
                DisableAndDestroyRejectedHotkey(component);
                return;
            }

            try
            {
                component.enabled = false;
                owner._hotkeyDisabledForCleanup = true;
            }
            catch
            {
                owner._hotkeyDisabledForCleanup = false;
                throw;
            }
        }

        private static void DisableAndDestroyRejectedHotkey(HotkeyBehaviour component)
        {
            Exception? disableFailure = null;
            Exception? destroyFailure = null;
            try
            {
                component.enabled = false;
            }
            catch (Exception error)
            {
                disableFailure = error;
            }

            try
            {
                UnityEngine.Object.Destroy(component);
            }
            catch (Exception error)
            {
                destroyFailure = error;
            }

            if (disableFailure != null && destroyFailure != null)
                throw new AggregateException("Rejected hotkey component disable and destruction both failed.", disableFailure, destroyFailure);
            if (disableFailure != null)
                throw new InvalidOperationException("Rejected hotkey component could not be disabled.", disableFailure);
            if (destroyFailure != null)
                throw new InvalidOperationException("Rejected hotkey component could not be destroyed.", destroyFailure);
        }

        // ----------------------------------------------------------------------------------
        // Patch wiring
        // ----------------------------------------------------------------------------------
        private ManagedPatchResult PatchGameplayAtomically()
        {
            RuntimePatchGate.SetActive(false);

            List<ResolvedHarmonyPatch> requiredPatches;
            try
            {
                requiredPatches = new List<ResolvedHarmonyPatch>
                {
                    ResolveRequiredPrefix(typeof(FarmhandBuilding), "Tick", typeof(FarmhandTick_Patch), nameof(FarmhandTick_Patch.Prefix)),
                    ResolveRequiredPrefix(typeof(FarmhandBuilding), "Removed", typeof(FarmhandRemoved_Patch), nameof(FarmhandRemoved_Patch.Prefix)),
                    ResolveRequiredPostfix(typeof(FarmhandView), "StartWorking", typeof(StartWorking_Patch), nameof(StartWorking_Patch.Postfix)),
                    ResolveRequiredPrefix(typeof(LocalFarmhandView), "UpdateGoingToTile", typeof(FarmhandWalk_Patch), nameof(FarmhandWalk_Patch.Prefix)),
                    ResolveRequiredPostfix(typeof(FarmhandBuilding), "get_MaxEnergy", typeof(MaxEnergy_Patch), nameof(MaxEnergy_Patch.Postfix)),
                    ResolveRequiredPrefix(typeof(FarmhandBuilding), "IncreaseEnergy", typeof(IncreaseEnergy_Patch), nameof(IncreaseEnergy_Patch.Prefix)),
                    ResolveRequiredPostfix(
                        typeof(FarmhandBuilding),
                        "get_Range",
                        typeof(Range_Patch),
                        nameof(Range_Patch.Postfix),
                        method => method.IsVirtual),
                    ResolveRequiredPrefix(typeof(LocalFarmhandView), "UpdateIdle", typeof(CutIdle_Patch), nameof(CutIdle_Patch.Prefix)),
                    ResolveRequiredPostfix(typeof(FarmData), "TryPerformFarmhandWork", typeof(WorkCommitDiag_Patch), nameof(WorkCommitDiag_Patch.Postfix)),
                    ResolveRequiredPostfix(typeof(FarmData), "ClearCurrentFarm", typeof(ClearCurrentFarm_Patch), nameof(ClearCurrentFarm_Patch.Postfix)),
                };

                if (BoostWorkDurationGlobal.Value)
                {
                    requiredPatches.Add(ResolveRequiredPostfix(typeof(GameGlobals.Game), "WorkDuration", typeof(WorkDurationGlobal_Patch), nameof(WorkDurationGlobal_Patch.Postfix)));
                }
            }
            catch (Exception error)
            {
                return new ManagedPatchResult(
                    false,
                    $"Could not resolve all required target and patch methods before patching: {error}");
            }

            _resolvedPatches = requiredPatches.ToArray();

            ManagedPatchResult result = _patchLifecycle.Activate(
                requiredPatches,
                ApplyResolvedPatch,
                UnpatchSelfAndVerifyNoOwnedResidue,
                HasExpectedHarmonyPatch,
                SetRuntimePatchGateWithVerification,
                SetWorkThrottleOwnerOrThrow,
                wantsOwner: false);
            if (result.Success)
                Log.LogInfo($"Harmony patch transaction applied all {requiredPatches.Count} required patches.");
            return result;
        }

        // Player.SkipWorkThrottle / WorkSpeedThrottle are public static bools (Player dump 22511/22520).
        // Shared with QoLMod through AppDomain data so one mod cannot lower the global
        // flag while another enabled mod still needs the bypass.
        private void SubscribeRuntimeSettingChanges()
        {
            if (_settingsSubscribed) return;

            _settingsSubscribed = true;
            try
            {
                Enabled.SettingChanged += OnRuntimeSettingChanged;
                RespectAntiCheatCap.SettingChanged += OnRuntimeSettingChanged;
                BypassWorkThrottle.SettingChanged += OnRuntimeSettingChanged;
                CutIdleTime.SettingChanged += OnRuntimeSettingChanged;
                IdleTimeRva.SettingChanged += OnRuntimeSettingChanged;
                IdleTimeAfterWorkRva.SettingChanged += OnRuntimeSettingChanged;
                TeleportDistanceRva.SettingChanged += OnRuntimeSettingChanged;
                IdleTimeValue.SettingChanged += OnRuntimeSettingChanged;
                IdleTimeAfterWorkValue.SettingChanged += OnRuntimeSettingChanged;
                TeleportDistanceValue.SettingChanged += OnRuntimeSettingChanged;
                SpeedMultiplier.SettingChanged += OnRuntimeSettingChanged;
                BoostWorkRate.SettingChanged += OnRuntimeSettingChanged;
            }
            catch (Exception subscriptionFailure)
            {
                try
                {
                    RemoveRuntimeSettingHandlers();
                    _settingsSubscribed = false;
                }
                catch (Exception cleanupFailure)
                {
                    throw new AggregateException(
                        "Runtime setting subscription failed and partial handlers could not be removed.",
                        subscriptionFailure,
                        cleanupFailure);
                }
                throw;
            }
        }

        private void UnsubscribeRuntimeSettingChanges()
        {
            if (!_settingsSubscribed) return;
            RemoveRuntimeSettingHandlers();
            _settingsSubscribed = false;
        }

        private void RemoveRuntimeSettingHandlers()
        {
            Enabled.SettingChanged -= OnRuntimeSettingChanged;
            RespectAntiCheatCap.SettingChanged -= OnRuntimeSettingChanged;
            BypassWorkThrottle.SettingChanged -= OnRuntimeSettingChanged;
            CutIdleTime.SettingChanged -= OnRuntimeSettingChanged;
            IdleTimeRva.SettingChanged -= OnRuntimeSettingChanged;
            IdleTimeAfterWorkRva.SettingChanged -= OnRuntimeSettingChanged;
            TeleportDistanceRva.SettingChanged -= OnRuntimeSettingChanged;
            IdleTimeValue.SettingChanged -= OnRuntimeSettingChanged;
            IdleTimeAfterWorkValue.SettingChanged -= OnRuntimeSettingChanged;
            TeleportDistanceValue.SettingChanged -= OnRuntimeSettingChanged;
            SpeedMultiplier.SettingChanged -= OnRuntimeSettingChanged;
            BoostWorkRate.SettingChanged -= OnRuntimeSettingChanged;
        }

        private void OnRuntimeSettingChanged(object? sender, EventArgs args)
        {
            FarmhandTick_Patch.ResetAccumulator();
            if (_runtimeFailure.NeedsCleanup)
            {
                DrainPendingRuntimeCleanup();
                return;
            }
            if (_runtimeStateReady && !_unloading)
                ReconcileRuntimeState("configuration changed");
        }

        private void ReconcileRuntimeState(string reason)
        {
            lock (_runtimeStateLock)
            {
                if (!_runtimeStateReady || _unloading) return;

                if (!_patchLifecycle.IsReady)
                {
                    FailClosedRuntimeState("required Harmony patch lifecycle is not ready");
                    return;
                }

                bool wantNativePatch = FarmhandRuntimePolicy.ShouldApplyNativeIdlePatch(
                    Enabled.Value,
                    CutIdleTime.Value,
                    RespectAntiCheatCap.Value,
                    _patchLifecycle.IsReady);
                NativeFloatPatchResult nativeResult = ReconcileNativeIdlePatch(wantNativePatch, reason);
                if (!nativeResult.Success)
                {
                    FailClosedRuntimeState($"native patch transition failed: {nativeResult.Message}");
                    return;
                }

                if (nativeResult.HadExternalDrift)
                    Log.LogWarning($"[idle] {nativeResult.Message}");

                bool wantOwner = FarmhandRuntimePolicy.ShouldOwnThrottle(
                    Enabled.Value,
                    BypassWorkThrottle.Value,
                    RespectAntiCheatCap.Value,
                    _patchLifecycle.IsReady);
                ManagedPatchResult ownerResult = _patchLifecycle.ReconcileOwner(wantOwner, SetWorkThrottleOwnerOrThrow);
                if (!ownerResult.Success)
                {
                    FailClosedRuntimeState($"work-throttle owner synchronization failed: {ownerResult.Message}");
                }
            }
        }

        private void FailClosedRuntimeState(string reason)
        {
            SafeLogError($"[farmhand] Runtime failure requires complete cleanup: {reason}");
            CleanupTransactionResult cleanup = CleanupRuntimeState(reason);
            if (!cleanup.Success)
                SafeLogError($"[farmhand] Runtime cleanup remains incomplete and can be retried during unload: {cleanup.Message}");
        }

        internal static void RequestRuntimeCleanupFromPatch(string source, Exception error)
        {
            RuntimePatchGate.SetActive(false);
            string reason = string.IsNullOrWhiteSpace(source)
                ? "Harmony callback failed"
                : source;
            NoThrowAction.Invoke(() =>
                reason = $"{reason}: {error.GetType().Name}: {error.Message}");

            Plugin? active = null;
            NoThrowAction.Invoke(() => active = ActiveInstance.Current);
            if (active == null)
            {
                SafeLogError($"[farmhand] Runtime gate closed, but no active plugin could record cleanup: {reason}");
                return;
            }

            active.MarkPendingRuntimeCleanup(reason);
        }

        private void MarkPendingRuntimeCleanup(string reason)
        {
            NoThrowAction.Invoke(() =>
            {
                lock (_runtimeStateLock)
                {
                    _runtimeStateReady = false;
                    _runtimeFailure.Mark(reason);
                }
            });
            SafeLogError($"[farmhand] Runtime gate closed; cleanup is pending: {reason}");
        }

        internal static void TryDrainPendingRuntimeCleanup()
        {
            Plugin? active = ActiveInstance.Current;
            active?.DrainPendingRuntimeCleanup();
        }

        private void DrainPendingRuntimeCleanup()
        {
            if (!_runtimeFailure.NeedsCleanup) return;

            string reason = _runtimeFailure.Reason;
            CleanupTransactionResult cleanup = CleanupRuntimeState(reason);
            if (!cleanup.Success)
                SafeLogError($"[farmhand] Deferred runtime cleanup remains incomplete and can be retried during unload: {cleanup.Message}");
        }

        private ManagedPatchResult DeactivateGameplayPatches()
        {
            RuntimePatchGate.SetActive(false);
            if (_resolvedPatches == null)
            {
                var failures = new List<Exception>();
                try { SetWorkThrottleOwnerOrThrow(false); }
                catch (Exception error) { failures.Add(error); }
                try { UnpatchSelfAndVerifyNoOwnedResidue(); }
                catch (Exception error) { failures.Add(error); }

                return failures.Count == 0
                    ? new ManagedPatchResult(true, "No resolved Harmony transaction remained active.")
                    : new ManagedPatchResult(
                        false,
                        new AggregateException("Fallback Harmony cleanup failed.", failures).ToString());
            }

            return _patchLifecycle.Deactivate(
                _resolvedPatches,
                UnpatchSelfAndVerifyNoOwnedResidue,
                HasExpectedHarmonyPatch,
                RuntimePatchGate.SetActive,
                SetWorkThrottleOwnerOrThrow);
        }

        private static void SetWorkThrottleOwnerOrThrow(bool want)
        {
            if (!SharedWorkThrottleBypass.SetOwner(MyPluginInfo.PLUGIN_GUID, want, Log))
                throw new InvalidOperationException("Could not synchronize Player.SkipWorkThrottle ownership.");
        }

        private static class SharedWorkThrottleBypass
        {
            private const string OwnersKey = "FarmTogether2.Mods.SkipWorkThrottleOwners";

            internal static bool SetOwner(string owner, bool want, ManualLogSource log)
            {
                try
                {
                    Dictionary<string, bool> owners = GetOwners();
                    lock (owners)
                    {
                        bool synchronized = SharedOwnerTransaction.TrySetOwner(
                            owners,
                            owner,
                            want,
                            value => Player.SkipWorkThrottle = value,
                            out bool sharedWant,
                            out string failure);
                        if (!synchronized)
                            throw new InvalidOperationException(failure);

                        NoThrowAction.Invoke(() =>
                            log.LogInfo($"[throttle] owner={owner} want={want}, Player.SkipWorkThrottle={Player.SkipWorkThrottle}, owners={owners.Count}"));
                        return true;
                    }
                }
                catch (Exception e)
                {
                    NoThrowAction.Invoke(() =>
                        log.LogWarning($"[throttle] Could not set Player.SkipWorkThrottle: {e.Message}"));
                    return false;
                }
            }

            private static Dictionary<string, bool> GetOwners()
            {
                object? existing = AppDomain.CurrentDomain.GetData(OwnersKey);
                if (existing is Dictionary<string, bool> owners) return owners;

                owners = new Dictionary<string, bool>(StringComparer.Ordinal);
                AppDomain.CurrentDomain.SetData(OwnersKey, owners);
                return owners;
            }
        }

        // ----------------------------------------------------------------------------------
        // Shared helpers used by the patches
        // ----------------------------------------------------------------------------------
        internal static float CurrentMultiplier()
        {
            return Enabled.Value ? ClampMultiplier(SpeedMultiplier.Value) : 1.0f;
        }

        internal static float ClampMultiplier(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v)) v = MinMultiplier;
            if (v < MinMultiplier) v = MinMultiplier;
            if (v > MaxMultiplier) v = MaxMultiplier;
            return Mathf.Round(v * 100f) / 100f;
        }

        internal static float ScaleDownDuration(float value, float multiplier)
        {
            if (value <= 0f || multiplier <= 1f) return value;
            float scaled = value / multiplier;
            return scaled < MinWorkDuration ? MinWorkDuration : scaled;
        }

        // PRIMARY farmhand-only work-time lever: after StartWorking sets this tile's durations,
        // shrink both the work duration and the matching animation duration by the same factor.
        internal static void ScaleFarmhandWorkDuration(FarmhandView view)
        {
            if (!Enabled.Value || !BoostWorkDuration.Value || view == null) return;
            float m = CurrentMultiplier();
            if (m <= 1f) return;

            _workDurationMember ??= FloatMember.Resolve(typeof(FarmhandView), "workDuration");
            _workAnimDurationMember ??= FloatMember.Resolve(typeof(FarmhandView), "workAnimationDuration");

            if (!_workDurationMember.Resolved || !_workAnimDurationMember.Resolved)
            {
                WarnWorkDurationOnce("both workDuration and workAnimationDuration must resolve on FarmhandView " +
                                     "before either value can be changed (interop layout differs); " +
                                     "enable BoostWorkDurationGlobal as a fallback");
                return;
            }

            var before = new FloatPair(
                _workDurationMember.Get(view),
                _workAnimDurationMember.Get(view));
            IntPtr viewPointer = view.Pointer;
            if (viewPointer == IntPtr.Zero)
                throw new InvalidOperationException("FarmhandView.Pointer was zero.");
            var viewIdentity = new NativeObjectIdentity(viewPointer, view.GetInstanceID());
            if (!WorkDurationOwnership.ShouldScale(viewIdentity, before))
            {
                if (DebugLog.Value)
                {
                    DebugThrottled(
                        "startwork-owned",
                        () => "[work] StartWorking left the plugin's last scaled duration pair unchanged; " +
                            "skipping duplicate scaling.");
                }
                return;
            }

            if (!WorkDurationScaling.TryScale(
                    _workDurationMember.Resolved,
                    _workAnimDurationMember.Resolved,
                    before,
                    m,
                    MinWorkDuration,
                    out FloatPair scaled))
                return;

            FloatPairTransaction.Write(
                before,
                scaled,
                value => _workDurationMember.Set(view, value),
                value => _workAnimDurationMember.Set(view, value));
            WorkDurationOwnership.Record(viewIdentity, scaled);

            if (DebugLog.Value)
                DebugThrottled("startwork", () =>
                    $"[work] StartWorking via {_workDurationMember.Kind}/{_workAnimDurationMember.Kind}: " +
                    $"workDuration {before.First:F3}->{scaled.First:F3}, " +
                    $"anim {before.Second:F3}->{scaled.Second:F3} (x{m})");
        }

        internal static void ResetWorkDurationOwnership()
        {
            WorkDurationOwnership.Reset();
        }

        private static void WarnWorkDurationOnce(string reason)
        {
            if (Interlocked.Exchange(ref _warnedWorkDuration, 1) != 0) return;
            SafeLogWarning($"[work] Farmhand work-duration boost inactive: {reason}");
        }

        // IDLE-CUT lever: UpdateIdle gates the dwell on (now - lastStateChangeTime >= IdleTime ~1s).
        // Backdating lastStateChangeTime each idle frame keeps that gate already-satisfied, so the
        // farmhand seeks its next tile almost immediately instead of standing for a second per tile.
        // Clock-agnostic: we subtract from the field's own value, beating any IdleTime threshold.
        internal static void SkipFarmhandIdle(FarmhandView view)
        {
            if (!Enabled.Value || !CutIdleTime.Value || RespectAntiCheatCap.Value || view == null) return;
            try
            {
                _lastStateChangeMember ??= FloatMember.Resolve(typeof(FarmhandView), "lastStateChangeTime");
                if (!_lastStateChangeMember.Resolved)
                {
                    if (Interlocked.Exchange(ref _warnedIdleCut, 1) == 0)
                        SafeLogWarning("[idle] could not resolve lastStateChangeTime; idle-cut inactive.");
                    return;
                }
                _lastStateChangeMember.Set(view, _lastStateChangeMember.Get(view) - 5f);
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref _warnedIdleCut, 1) == 0)
                    SafeLogWarning($"[idle] idle-cut inactive: {e.Message}");
                throw;
            }
        }

        // ----------------------------------------------------------------------------------
        // Layer 3: RVA float patches for the inlined LocalFarmhandView idle/teleport consts.
        // ----------------------------------------------------------------------------------
        private NativeFloatPatchResult ReconcileNativeIdlePatch(bool shouldApply, string reason)
        {
            bool idleSet = !string.IsNullOrWhiteSpace(IdleTimeRva.Value);
            bool afterWorkSet = !string.IsNullOrWhiteSpace(IdleTimeAfterWorkRva.Value);
            bool teleportSet = !string.IsNullOrWhiteSpace(TeleportDistanceRva.Value);
            bool anyRvaSet = idleSet || afterWorkSet || teleportSet;

            if (!shouldApply || !anyRvaSet)
            {
                NativeFloatPatchResult restored = RestoreCurrentNativeIdlePatch();
                if (restored.Success && !anyRvaSet)
                    return new NativeFloatPatchResult(true, false, "Native idle RVAs are empty; the optional patch is inactive.");
                return restored;
            }

            if (!idleSet || !afterWorkSet || !teleportSet)
            {
                NativeFloatPatchResult restored = RestoreCurrentNativeIdlePatch();
                if (!restored.Success) return restored;
                SafeLogWarning("[idle] Set all three RVAs together; the native patch remains inactive.");
                return new NativeFloatPatchResult(true, false, "The native RVA configuration is incomplete.");
            }

            if (!RvaParser.TryParse(IdleTimeRva.Value, out uint idleRva) ||
                !RvaParser.TryParse(IdleTimeAfterWorkRva.Value, out uint afterWorkRva) ||
                !RvaParser.TryParse(TeleportDistanceRva.Value, out uint teleportRva))
            {
                NativeFloatPatchResult restored = RestoreCurrentNativeIdlePatch();
                if (!restored.Success) return restored;
                SafeLogWarning("[idle] RVAs must be unsigned hexadecimal or decimal values; the native patch remains inactive.");
                return new NativeFloatPatchResult(true, false, "The native RVA configuration is invalid.");
            }

            string key = $"{idleRva:X8}:{afterWorkRva:X8}:{teleportRva:X8}";
            if (_nativeIdlePatchSet != null && !string.Equals(_nativeIdlePatchKey, key, StringComparison.Ordinal))
            {
                NativeFloatPatchResult restored = RestoreCurrentNativeIdlePatch();
                if (!restored.Success) return restored;
            }

            if (_nativeIdlePatchSet == null)
            {
                if (!TryFindModule("GameAssembly.dll", out NativeModuleInfo module, out string moduleFailure))
                    return new NativeFloatPatchResult(false, false, moduleFailure);

                var memory = new ProcessNativeFloatMemory(module.BaseAddress, module.MemorySize);
                _nativeIdlePatchSet = new NativeFloatPatchSet(
                    memory,
                    new NativeFloatPatchTarget(idleRva, Vanilla_IdleTime, "IdleTime"),
                    new NativeFloatPatchTarget(afterWorkRva, Vanilla_IdleTime_AfterWork, "IdleTime_AfterWork"),
                    new NativeFloatPatchTarget(teleportRva, Vanilla_TeleportDistance, "TeleportDistance"));
                _nativeIdlePatchKey = key;
            }

            NativeFloatPatchResult result = _nativeIdlePatchSet.Reconcile(
                true,
                IdleTimeValue.Value,
                IdleTimeAfterWorkValue.Value,
                TeleportDistanceValue.Value);
            if (result.Success)
                SafeLogInfo($"[idle] Native idle patch synchronized ({reason}, module-bounded transaction).");
            return result;
        }

        private NativeFloatPatchResult RestoreCurrentNativeIdlePatch()
        {
            if (_nativeIdlePatchSet == null)
                return new NativeFloatPatchResult(true, false, "Native idle patch is inactive.");

            NativeFloatPatchResult result = _nativeIdlePatchSet.Reconcile(false);
            if (result.Success && !result.Active && !result.Uncertain)
            {
                _nativeIdlePatchSet = null;
                _nativeIdlePatchKey = null;
            }
            if (result.HadExternalDrift)
                SafeLogWarning($"[idle] {result.Message}");
            return result;
        }

        private readonly struct NativeModuleInfo
        {
            internal NativeModuleInfo(IntPtr baseAddress, uint memorySize)
            {
                BaseAddress = baseAddress;
                MemorySize = memorySize;
            }

            internal IntPtr BaseAddress { get; }
            internal uint MemorySize { get; }
        }

        private static bool TryFindModule(
            string moduleName,
            out NativeModuleInfo moduleInfo,
            out string failure)
        {
            try
            {
                using Process process = Process.GetCurrentProcess();
                foreach (ProcessModule module in process.Modules)
                {
                    if (!string.Equals(module.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int moduleMemorySize = module.ModuleMemorySize;
                    if (moduleMemorySize <= 0)
                    {
                        moduleInfo = default;
                        failure = $"[idle] {moduleName} reported invalid ModuleMemorySize {moduleMemorySize}.";
                        return false;
                    }

                    moduleInfo = new NativeModuleInfo(module.BaseAddress, checked((uint)moduleMemorySize));
                    failure = string.Empty;
                    return true;
                }

                moduleInfo = default;
                failure = $"[idle] {moduleName} module was not found.";
                return false;
            }
            catch (Exception error)
            {
                moduleInfo = default;
                failure = $"[idle] Could not inspect {moduleName}: {error.Message}";
                return false;
            }
        }

        private sealed class ProcessNativeFloatMemory : INativeFloatMemory, IProtectedMemoryAccess
        {
            private readonly IntPtr _moduleBase;
            private readonly uint _moduleSize;

            internal ProcessNativeFloatMemory(IntPtr moduleBase, uint moduleSize)
            {
                if (moduleBase == IntPtr.Zero) throw new ArgumentException("Module base cannot be zero.", nameof(moduleBase));
                if (moduleSize == 0u) throw new ArgumentOutOfRangeException(nameof(moduleSize));
                _moduleBase = moduleBase;
                _moduleSize = moduleSize;
            }

            public bool IsRangeValid(uint rva, uint byteCount) =>
                NativeAddressRange.Contains(_moduleSize, rva, byteCount);

            public byte[] ReadBytes(uint rva, int byteCount)
            {
                if (byteCount < 0 || !IsRangeValid(rva, checked((uint)byteCount)))
                    throw new ArgumentOutOfRangeException(nameof(rva), "Native read is outside GameAssembly.dll.");

                byte[] bytes = new byte[byteCount];
                Marshal.Copy(AddressOf(rva), bytes, 0, byteCount);
                return bytes;
            }

            public ProtectedWriteResult WriteBytes(
                uint rva,
                byte[] bytes,
                uint? originalProtectionToRestore)
            {
                return ProtectedMemoryWriter.Write(this, rva, bytes, originalProtectionToRestore);
            }

            public ProtectionRestoreResult RetryRestoreProtection(
                uint rva,
                uint byteCount,
                uint originalProtection)
            {
                return ProtectedMemoryWriter.RestoreProtection(
                    this,
                    rva,
                    byteCount,
                    originalProtection);
            }

            public uint MakeWritable(uint rva, uint byteCount)
            {
                AssertRange(rva, byteCount);
                if (!VirtualProtect(AddressOf(rva), new UIntPtr(byteCount), PageExecuteReadWrite, out uint oldProtect))
                    throw new InvalidOperationException(
                        $"VirtualProtect could not enable writes at RVA 0x{rva:X} (Win32 {Marshal.GetLastWin32Error()}).");
                return oldProtect;
            }

            public void CopyBytes(uint rva, byte[] bytes)
            {
                if (bytes == null) throw new ArgumentNullException(nameof(bytes));
                AssertRange(rva, checked((uint)bytes.Length));
                Marshal.Copy(bytes, 0, AddressOf(rva), bytes.Length);
            }

            public void RestoreProtection(uint rva, uint byteCount, uint protection)
            {
                AssertRange(rva, byteCount);
                if (!VirtualProtect(AddressOf(rva), new UIntPtr(byteCount), protection, out _))
                    throw new InvalidOperationException(
                        $"VirtualProtect could not restore protection at RVA 0x{rva:X} (Win32 {Marshal.GetLastWin32Error()}).");
            }

            private IntPtr AddressOf(uint rva) =>
                new IntPtr(checked(_moduleBase.ToInt64() + (long)rva));

            private void AssertRange(uint rva, uint byteCount)
            {
                if (!IsRangeValid(rva, byteCount))
                    throw new ArgumentOutOfRangeException(nameof(rva), "Native range is outside GameAssembly.dll.");
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        // ----------------------------------------------------------------------------------
        // Harmony patch helpers. Every configured feature is guarded inside its patch, so the
        // supported-build patch set can be installed as one required transaction.
        // ----------------------------------------------------------------------------------
        private readonly struct ResolvedHarmonyPatch
        {
            internal ResolvedHarmonyPatch(MethodInfo target, MethodInfo patch, bool prefix)
            {
                Target = target;
                Patch = patch;
                Prefix = prefix;
            }

            internal MethodInfo Target { get; }
            internal MethodInfo Patch { get; }
            internal bool Prefix { get; }
        }

        private static ResolvedHarmonyPatch ResolveRequiredPostfix(
            Type targetType,
            string targetName,
            Type patchType,
            string postfixName,
            Func<MethodInfo, bool>? targetFilter = null)
        {
            MethodInfo target = FindMethod(targetType, targetName, targetFilter)
                ?? throw new MissingMethodException(targetType.FullName, targetName);
            MethodInfo postfix = AccessTools.Method(patchType, postfixName)
                ?? throw new MissingMethodException(patchType.FullName, postfixName);
            return new ResolvedHarmonyPatch(target, postfix, prefix: false);
        }

        private static ResolvedHarmonyPatch ResolveRequiredPrefix(
            Type targetType,
            string targetName,
            Type patchType,
            string prefixName)
        {
            MethodInfo target = FindMethod(targetType, targetName)
                ?? throw new MissingMethodException(targetType.FullName, targetName);
            MethodInfo prefix = AccessTools.Method(patchType, prefixName)
                ?? throw new MissingMethodException(patchType.FullName, prefixName);
            return new ResolvedHarmonyPatch(target, prefix, prefix: true);
        }

        private void ApplyResolvedPatch(ResolvedHarmonyPatch patch)
        {
            if (patch.Prefix)
                _harmony.Patch(patch.Target, prefix: new HarmonyMethod(patch.Patch));
            else
                _harmony.Patch(patch.Target, postfix: new HarmonyMethod(patch.Patch));

            Log.LogInfo(
                $"Patched {patch.Target.DeclaringType?.Name}.{patch.Target.Name} with " +
                $"{patch.Patch.DeclaringType?.Name}.{patch.Patch.Name}");
        }

        private static bool HasExpectedHarmonyPatch(ResolvedHarmonyPatch patch)
        {
            Patches? patchInfo = Harmony.GetPatchInfo(patch.Target);
            if (patchInfo == null) return false;

            IEnumerable<Patch> candidates = patch.Prefix
                ? patchInfo.Prefixes
                : patchInfo.Postfixes;
            int matches = 0;
            foreach (Patch candidate in candidates)
            {
                if (string.Equals(candidate.owner, MyPluginInfo.PLUGIN_GUID, StringComparison.Ordinal) &&
                    candidate.PatchMethod == patch.Patch)
                {
                    matches++;
                }
            }

            return matches == 1;
        }

        private void SetRuntimePatchGateWithVerification(bool active)
        {
            if (active)
                VerifyExactOwnedHarmonySet();
            RuntimePatchGate.SetActive(active);
        }

        private void VerifyExactOwnedHarmonySet()
        {
            ResolvedHarmonyPatch[] expected = _resolvedPatches
                ?? throw new InvalidOperationException("Required Harmony patches were not resolved.");

            for (int index = 0; index < expected.Length; index++)
            {
                if (!HasExpectedHarmonyPatch(expected[index]))
                {
                    throw new InvalidOperationException(
                        $"Required Harmony patch {index} does not have exactly one expected " +
                        $"{(expected[index].Prefix ? "prefix" : "postfix")} method.");
                }
            }

            int ownedPatchCount = CountAllOwnedHarmonyPatches();
            if (ownedPatchCount != expected.Length)
            {
                throw new InvalidOperationException(
                    $"Harmony owner {MyPluginInfo.PLUGIN_GUID} has {ownedPatchCount} patches; " +
                    $"exactly {expected.Length} resolved patches are required.");
            }
        }

        private void UnpatchSelfAndVerifyNoOwnedResidue()
        {
            _harmony.UnpatchSelf();
            int residue = CountAllOwnedHarmonyPatches();
            if (residue != 0)
            {
                throw new InvalidOperationException(
                    $"Harmony owner {MyPluginInfo.PLUGIN_GUID} still has {residue} patch(es) after UnpatchSelf.");
            }
        }

        private static int CountAllOwnedHarmonyPatches()
        {
            int count = 0;
            foreach (MethodBase target in Harmony.GetAllPatchedMethods())
            {
                Patches? patchInfo = Harmony.GetPatchInfo(target);
                if (patchInfo == null) continue;

                count += CountOwnedHarmonyPatches(patchInfo.Prefixes);
                count += CountOwnedHarmonyPatches(patchInfo.Postfixes);
                count += CountOwnedHarmonyPatches(patchInfo.Transpilers);
                count += CountOwnedHarmonyPatches(patchInfo.Finalizers);
                count += CountOwnedHarmonyPatches(patchInfo.ILManipulators);
            }

            return count;
        }

        private static int CountOwnedHarmonyPatches(IEnumerable<Patch> patches)
        {
            int count = 0;
            foreach (Patch patch in patches)
            {
                if (string.Equals(patch.owner, MyPluginInfo.PLUGIN_GUID, StringComparison.Ordinal))
                    count++;
            }

            return count;
        }

        private static MethodInfo? FindMethod(
            Type targetType,
            string targetName,
            Func<MethodInfo, bool>? targetFilter = null)
        {
            string shortName = targetName.Contains(".")
                ? targetName.Substring(targetName.LastIndexOf('.') + 1)
                : targetName;

            MethodInfo? selected = null;
            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(targetType))
            {
                if (method.Name != targetName && !method.Name.EndsWith("." + shortName, StringComparison.Ordinal))
                    continue;
                if (targetFilter != null && !targetFilter(method)) continue;
                if (selected != null)
                    throw new AmbiguousMatchException(
                        $"Multiple methods match {targetType.FullName}.{targetName}; an exact filter is required.");
                selected = method;
            }
            return selected;
        }

        // ----------------------------------------------------------------------------------
        // Throttled debug logging
        // ----------------------------------------------------------------------------------
        private static readonly System.Collections.Generic.Dictionary<string, float> _lastLogAt =
            new System.Collections.Generic.Dictionary<string, float>();
        private static readonly object _debugLogLock = new object();

        internal static void DebugThrottled(string key, Func<string> messageFactory)
        {
            NoThrowAction.Invoke(() =>
            {
                if (!DebugLog.Value) return;
                float now = Time.realtimeSinceStartup;
                lock (_debugLogLock)
                {
                    if (_lastLogAt.TryGetValue(key, out float last) && now - last < 1.0f) return;
                    _lastLogAt[key] = now;
                }

                string? message = LazyDebugMessage.Create(DebugLog.Value, messageFactory);
                if (message != null) SafeLogInfo(message);
            });
        }

        internal static void SafeLogInfo(string message)
        {
            NoThrowAction.Invoke(() => Log?.LogInfo(message));
        }

        internal static void SafeLogWarning(string message)
        {
            NoThrowAction.Invoke(() => Log?.LogWarning(message));
        }

        internal static void SafeLogError(string message)
        {
            NoThrowAction.Invoke(() => Log?.LogError(message));
        }

        // Resolves a float-typed member by name as either a property (preferred for Il2CppInterop
        // fields) or a backing field, and reads/writes it via reflection.
        internal sealed class FloatMember
        {
            private readonly PropertyInfo? _prop;
            private readonly FieldInfo? _field;
            private FloatMember(PropertyInfo? p, FieldInfo? f) { _prop = p; _field = f; }

            internal bool Resolved => _prop != null || _field != null;
            internal string Kind => _prop != null ? "property" : (_field != null ? "field" : "none");

            internal static FloatMember Resolve(Type type, string name)
            {
                PropertyInfo? p = AccessTools.Property(type, name);
                if (p != null && p.CanRead && p.CanWrite) return new FloatMember(p, null);
                FieldInfo? f = AccessTools.Field(type, name);
                return new FloatMember(null, f);
            }

            internal float Get(object instance)
            {
                object? v = _prop != null ? _prop.GetValue(instance) : _field?.GetValue(instance);
                return v == null ? 0f : Convert.ToSingle(v);
            }

            internal void Set(object instance, float value)
            {
                if (_prop != null) _prop.SetValue(instance, Box(value, _prop.PropertyType));
                else if (_field != null) _field.SetValue(instance, Box(value, _field.FieldType));
            }

            // Build 26706497 stores FarmhandView.lastStateChangeTime as a double. The idle cut
            // still computes in seconds, then writes the member's real type.
            private static object Box(float value, Type type)
            {
                if (type == typeof(float)) return value;
                if (type == typeof(double)) return (double)value;
                throw new InvalidOperationException($"Float member type '{type.FullName}' is not a float or double.");
            }
        }
    }

    // === PRIMARY: farmhand-only per-tile work time (FarmhandView.StartWorking) ============
    internal static class StartWorking_Patch
    {
        internal static void Postfix(FarmhandView __instance)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                Plugin.ScaleFarmhandWorkDuration(__instance);
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmhandView.StartWorking postfix failed", error);
            }
        }
    }

    // === FALLBACK: shared work-duration source for every usingVehicle=false call =============
    internal static class WorkDurationGlobal_Patch
    {
        internal static void Postfix(ref float __result, ref float animationDuration, bool usingVehicle)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.Enabled.Value || !Plugin.BoostWorkDurationGlobal.Value || usingVehicle) return;
                float m = Plugin.CurrentMultiplier();
                if (m <= 1f) return;

                float before = __result;
                __result = Plugin.ScaleDownDuration(__result, m);
                animationDuration = Plugin.ScaleDownDuration(animationDuration, m);
                if (Plugin.DebugLog.Value)
                {
                    float after = __result;
                    Plugin.DebugThrottled("workdur", () =>
                        $"[work] WorkDuration(global) {before:F3}->{after:F3} (x{m})");
                }
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("GameGlobals.Game.WorkDuration postfix failed", error);
            }
        }
    }

    // === Movement argument used by LocalFarmhandView.UpdateGoingToTile =====================
    // Scale the method's float argument (positional __0). Conservative mode still allows the
    // configured multiplier but caps the resulting argument at NpcSpeedMax (1.95).
    internal static class FarmhandWalk_Patch
    {
        internal static void Prefix(ref float __0)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.Enabled.Value || !Plugin.BoostMovement.Value) return;
                float m = Plugin.CurrentMultiplier();
                if (m <= 1f) return;

                float before = __0;
                __0 *= m;
                if (Plugin.RespectAntiCheatCap.Value && __0 > Plugin.NpcSpeedMax)
                    __0 = Plugin.NpcSpeedMax;
                if (Plugin.DebugLog.Value)
                {
                    float after = __0;
                    Plugin.DebugThrottled("walk", () =>
                        $"[walk] Farmhand walk speed {before:F2}->{after:F2} (x{m})");
                }
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("LocalFarmhandView.UpdateGoingToTile prefix failed", error);
            }
        }
    }

    // === Per-farmhand energy ceiling (FarmhandBuilding.get_MaxEnergy) =====================
    internal static class MaxEnergy_Patch
    {
        internal static void Postfix(ref uint __result)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.Enabled.Value || !Plugin.BoostEnergy.Value) return;
                if (Plugin.RespectAntiCheatCap.Value)
                {
                    if (__result > Plugin.Farmhand_MaxEnergy) __result = Plugin.Farmhand_MaxEnergy;
                    return;
                }
                float m = Plugin.CurrentMultiplier();
                if (m <= 1f) return;
                double boosted = __result * (double)m;
                __result = boosted >= uint.MaxValue ? uint.MaxValue : (uint)boosted;
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmhandBuilding.get_MaxEnergy postfix failed", error);
            }
        }
    }

    // === Energy refill amount (FarmhandBuilding.IncreaseEnergy) ===========================
    internal static class IncreaseEnergy_Patch
    {
        internal static void Prefix(ref uint energy)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.Enabled.Value || !Plugin.BoostEnergy.Value || Plugin.RespectAntiCheatCap.Value) return;
                float m = Plugin.CurrentMultiplier();
                if (m <= 1f) return;
                double boosted = energy * (double)m;
                energy = boosted >= uint.MaxValue ? uint.MaxValue : (uint)boosted;
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmhandBuilding.IncreaseEnergy prefix failed", error);
            }
        }
    }

    // === Per-building tick input (FarmhandBuilding.Tick) ================================
    // Scale ticksPassed before the game handles this building's tick-based work and energy state.
    // Separate accumulators preserve fractional multipliers without moving remainder between workers.
    internal static class FarmhandTick_Patch
    {
        private static readonly NativeIdentityFractionalTickAccumulators TickAccumulators =
            new NativeIdentityFractionalTickAccumulators();
        private static int _warnedTickIdentityFailure;
        private static int _warnedRemovalIdentityFailure;

        internal static void ResetAccumulator() => TickAccumulators.Reset();

        internal static void RemoveAccumulator(FarmhandBuilding instance)
        {
            if (!TryGetIdentity(
                    instance,
                    ref _warnedRemovalIdentityFailure,
                    "the stale tick accumulator could not be removed",
                    out IntPtr pointer,
                    out uint buildingId)) return;
            TickAccumulators.Remove(pointer, buildingId);
        }

        internal static void Prefix(FarmhandBuilding __instance, ref uint ticksPassed)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.Enabled.Value || !Plugin.BoostWorkRate.Value || Plugin.RespectAntiCheatCap.Value) return;
                if (__instance == null) return;
                float m = Plugin.CurrentMultiplier();
                if (m <= 1f || ticksPassed == 0u) return;
                if (!TryGetIdentity(
                        __instance,
                        ref _warnedTickIdentityFailure,
                        "ticksPassed remains unchanged",
                        out IntPtr pointer,
                        out uint buildingId)) return;
                uint before = ticksPassed;
                ticksPassed = TickAccumulators.Scale(pointer, buildingId, ticksPassed, m);
                if (Plugin.DebugLog.Value)
                {
                    uint after = ticksPassed;
                    Plugin.DebugThrottled("tick", () =>
                        $"[tick] FarmhandBuilding.Tick ticksPassed {before}->{after} (x{m})");
                }
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmhandBuilding.Tick prefix failed", error);
            }
        }

        private static bool TryGetIdentity(
            FarmhandBuilding instance,
            ref int warningState,
            string failureEffect,
            out IntPtr pointer,
            out uint buildingId)
        {
            try
            {
                pointer = instance.Pointer;
                buildingId = instance.Id;
                if (pointer == IntPtr.Zero)
                    throw new InvalidOperationException("FarmhandBuilding.Pointer was zero.");
                return true;
            }
            catch (Exception error)
            {
                pointer = IntPtr.Zero;
                buildingId = 0u;
                if (Interlocked.Exchange(ref warningState, 1) == 0)
                {
                    Plugin.SafeLogWarning(
                        $"[tick] Farmhand identity could not be read; {failureEffect}: " +
                        $"{error.GetType().Name}: {error.Message}");
                }
                return false;
            }
        }
    }

    internal static class FarmhandRemoved_Patch
    {
        internal static void Prefix(FarmhandBuilding __instance)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (__instance == null) return;
                FarmhandTick_Patch.RemoveAccumulator(__instance);
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmhandBuilding.Removed prefix failed", error);
            }
        }
    }

    internal static class ClearCurrentFarm_Patch
    {
        internal static void Postfix()
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                FarmhandTick_Patch.ResetAccumulator();
                Plugin.ResetWorkDurationOwnership();
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmData.ClearCurrentFarm postfix failed", error);
            }
        }
    }

    // === Farmhand work-area reach (FarmhandBuilding.get_Range) ============================
    internal static class Range_Patch
    {
        internal static void Postfix(ref Int2 __result)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.Enabled.Value || !Plugin.BoostRange.Value) return;

                int target = Plugin.MaxWorkRange.Value;
                int hardMax = Plugin.RespectAntiCheatCap.Value ? Plugin.Farmhand_MaxRange : Plugin.PermissionsBuilding_MaxRange;
                if (target < 3) target = 3;
                if (target > hardMax) target = hardMax;

                // Expand toward the requested target, then enforce the active hard cap.
                if (__result.x < target) __result.x = target;
                if (__result.y < target) __result.y = target;
                if (__result.x > hardMax) __result.x = hardMax;
                if (__result.y > hardMax) __result.y = hardMax;
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmhandBuilding.get_Range postfix failed", error);
            }
        }
    }

    // === Idle-cut: collapse the ~1s dwell between tiles (LocalFarmhandView.UpdateIdle) =====
    internal static class CutIdle_Patch
    {
        internal static void Prefix(LocalFarmhandView __instance)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                Plugin.SkipFarmhandIdle(__instance);
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("LocalFarmhandView.UpdateIdle prefix failed", error);
            }
        }
    }

    // === Diagnostics only: count successful TryPerformFarmhandWork return values =============
    // This counter records calls returning true while DebugLog is enabled. It is useful for
    // comparing activity, but does not by itself prove which caller produced the work or the
    // resulting long-term throughput.
    internal static class WorkCommitDiag_Patch
    {
        private static long _commits;

        internal static void Postfix(bool __result)
        {
            try
            {
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.DebugLog.Value || !__result) return;
                long commits = Interlocked.Increment(ref _commits);
                Plugin.DebugThrottled("commit", () =>
                    $"[commit] Farmhand committed real tile work (total {commits}).");
            }
            catch (Exception error)
            {
                Plugin.RequestRuntimeCleanupFromPatch("FarmData.TryPerformFarmhandWork postfix failed", error);
            }
        }
    }

    public class HotkeyBehaviour : MonoBehaviour
    {
        public HotkeyBehaviour(IntPtr ptr) : base(ptr) { }

        private float _popupUntil;
        private string _popupText = "";
        private bool _callbackDisabled;
        // Set once if IMGUI throws (e.g. "Method unstripping failed" after a game update) so we stop
        // re-throwing every frame the popup is visible. Mirrors AutoSellMod's OnGUI fail-safe.
        private static bool _guiUnsupported;

        private void Awake()
        {
            try
            {
                Plugin.RegisterHotkeyBehaviour(this);
            }
            catch (Exception error)
            {
                try { enabled = false; }
                catch { }
                try { UnityEngine.Object.Destroy(this); }
                catch { }
                LogCallbackFailure(
                    $"[farmhand] Hotkey Awake callback failed: " +
                    $"{error.GetType().Name}: {error.Message}");
            }
        }

        private void Update()
        {
            try
            {
                if (!RuntimePatchGate.IsActive)
                {
                    Plugin.TryDrainPendingRuntimeCleanup();
                    return;
                }
                if (_callbackDisabled) return;

                if (Input.GetKeyDown(Plugin.ToggleKey.Value))
                {
                    bool now = !Plugin.Enabled.Value;
                    Plugin.Enabled.Value = now;
                    Popup(now ? $"Farmhand Boost: ON  (x{Plugin.SpeedMultiplier.Value})" : "Farmhand Boost: OFF");
                }
                if (Input.GetKeyDown(Plugin.SpeedUpKey.Value)) AdjustMultiplier(+Plugin.MultiplierStep.Value);
                if (Input.GetKeyDown(Plugin.SpeedDownKey.Value)) AdjustMultiplier(-Plugin.MultiplierStep.Value);
            }
            catch (Exception error)
            {
                _callbackDisabled = true;
                // Keep this component enabled as the deferred runtime-cleanup pump. Only
                // hotkey and popup handling stay disabled after an input callback fails.
                LogCallbackFailure(
                    $"[farmhand] Hotkey Update callback failed: " +
                    $"{error.GetType().Name}: {error.Message}");
            }
        }

        private void AdjustMultiplier(float delta)
        {
            float v = Plugin.ClampMultiplier(Plugin.SpeedMultiplier.Value + delta);
            Plugin.SpeedMultiplier.Value = v;
            string note = !Plugin.Enabled.Value ? $"  (boost OFF — press {Plugin.ToggleKey.Value})"
                        : Plugin.RespectAntiCheatCap.Value ? "  (conservative caps active)"
                        : "";
            Popup($"Farmhand Speed: x{v}{note}");
        }

        private void Popup(string text)
        {
            _popupText = text;
            _popupUntil = Time.realtimeSinceStartup + 2f;
            Plugin.Log.LogInfo(text);
        }

        private void OnGUI()
        {
            try
            {
                if (_callbackDisabled) return;
                if (!RuntimePatchGate.IsActive) return;
                if (!Plugin.ShowTogglePopup.Value) return;
                if (Time.realtimeSinceStartup > _popupUntil) return;
                if (_guiUnsupported) return;

                var style = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold };
                style.normal.textColor = Color.black;
                GUI.Label(new Rect(22, 52, 760, 40), _popupText, style);
                style.normal.textColor = Color.white;
                GUI.Label(new Rect(20, 50, 760, 40), _popupText, style);
            }
            catch (Exception e)
            {
                // IMGUI not unstrippable on this build — disable the popup for the session instead of
                // throwing every frame. Hotkeys still work. Set ShowTogglePopup=false to silence for good.
                _guiUnsupported = true;
                LogCallbackFailure(
                    $"[farmhand] Toggle popup disabled this session: IMGUI unavailable " +
                    $"({e.GetType().Name}: {e.Message}).");
            }
        }

        private static void LogCallbackFailure(string message)
        {
            try
            {
                Plugin.Log.LogWarning(message);
            }
            catch
            {
                // Unity and IL2CPP callback boundaries must never propagate diagnostic failures.
            }
        }
    }
}
