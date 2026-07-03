using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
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
//     (3708) — OPTIONAL fallback: shared by farmhands AND the player's manual hand-work
//     (both pass usingVehicle=false), so enabling it also speeds your own hand-work.
//   * FarmhandView.get_Speed()                                        (36981, public float) —
//     walking speed between tiles; clamp to NpcSpeedMax (1.95) in conservative mode.
//   * FarmhandBuilding.get_MaxEnergy()                                (75748, private uint) +
//     FarmhandBuilding.IncreaseEnergy(uint)                           (75817, public)       —
//     longer uptime so faster workers don't idle on empty energy sooner.
//   * FarmhandBuilding.get_Range()                                    (75760, Int2)         —
//     widen one worker's work area (more tiles per dispatch).
//   * LocalFarmhandView IdleTime/IdleTime_AfterWork/TeleportDistance  (37038/37037/37036)   —
//     inlined consts; need RVA float patches (Layer 3, off + needs RVAs).
//   * FarmhandBuilding.Work(...)                                      (75808, Slot 20)      —
//     authoritative per-tile commit; hooked ONLY for DebugLog verification.
//
// SAFETY: every change is client-side. The only anti-cheat is the player's own
// WorkSpeedThrottle (>20 works / 5s, Player dump 22511-22516); aggregated fast farmhands
// trip it, so when RespectAntiCheatCap=false we set Player.SkipWorkThrottle=true (22520) —
// the exact bypass QoLMod uses. Never touches Steam/VAC. RespectAntiCheatCap=true clamps
// movement/energy/range to vanilla limits for multiplayer.
// Hotkeys (rebindable): F9 toggle, ']' faster, '[' slower.

namespace FarmTogether2.FarmhandSpeedMod
{
    [BepInPlugin(MyPluginInfo.PLUGIN_GUID, MyPluginInfo.PLUGIN_NAME, MyPluginInfo.PLUGIN_VERSION)]
    public class Plugin : BasePlugin
    {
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
        internal static ConfigEntry<bool> BoostWorkRate = null!;            // THE real throughput lever (server tick)
        internal static ConfigEntry<bool> BoostWorkDuration = null!;        // view-only: keeps animation in sync
        internal static ConfigEntry<bool> BoostWorkDurationGlobal = null!;  // fallback, also affects player hand-work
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
        internal const uint  Farmhand_MaxEnergy = 14400u;      // GameGlobals.Game.Farmhand_MaxEnergy (3589)
        internal const int   Farmhand_MaxRange = 18;           // GameGlobals.Game.Farmhand_MaxRange (3597)
        internal const int   PermissionsBuilding_MaxRange = 36;// GameGlobals.Game.PermissionsBuilding_MaxRange (3588)
        internal const float MinWorkDuration = 0.02f;          // never drive a tile's work time to ~0

        // Vanilla const values the RVA idle-cut patch expects to overwrite (dump 37036-37038).
        internal const float Vanilla_IdleTime = 1.0f;
        internal const float Vanilla_IdleTime_AfterWork = 0.1f;
        internal const float Vanilla_TeleportDistance = 15.0f;

        internal const float MinMultiplier = 1.0f;
        internal const float MaxMultiplier = 10.0f;

        private const uint PageExecuteReadWrite = 0x40;

        private readonly Harmony _harmony = new Harmony(MyPluginInfo.PLUGIN_GUID);

        // Lazily resolved farmhand work-duration members (property or field on the interop type).
        private static FloatMember? _workDurationMember;
        private static FloatMember? _workAnimDurationMember;
        private static bool _warnedWorkDuration;

        // FarmhandView.lastStateChangeTime (0x70) — backdated to collapse the idle dwell between tiles.
        private static FloatMember? _lastStateChangeMember;
        private static bool _warnedIdleCut;

        public override void Load()
        {
            Log = base.Log;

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
                "TRUE = conservative multiplayer mode: clamp movement to NpcSpeedMax, energy to MaxEnergy, " +
                "range to Farmhand_MaxRange, and do NOT bypass the work throttle. FALSE = full effect (solo).");
            BypassWorkThrottle = Config.Bind("Speed", "BypassWorkThrottle", true,
                "Set Player.SkipWorkThrottle so many fast farmhands aren't self-limited (>20 works/5s). " +
                "Only applied when RespectAntiCheatCap is FALSE.");

            BoostWorkRate = Config.Bind("Factors", "BoostWorkRate", true,
                "THE REAL throughput lever: multiply the farmhand BUILDING's server tick rate " +
                "(FarmhandBuilding.Tick ticksPassed ×mult) so it actually harvests/plants faster. Without this, " +
                "the other Boost* options only change visuals — real work rate is server-driven. " +
                "Drains energy faster too (pair with BoostEnergy). Off in conservative mode (would trip the work throttle).");
            BoostWorkDuration = Config.Bind("Factors", "BoostWorkDuration", true,
                "VISUAL SYNC: shorten each tile's work animation by hooking FarmhandView.StartWorking " +
                "(scales workDuration + workAnimationDuration together) so the view keeps up with BoostWorkRate.");
            BoostWorkDurationGlobal = Config.Bind("Factors", "BoostWorkDurationGlobal", false,
                "FALLBACK: hook GameGlobals.Game.WorkDuration directly. Works even if the primary path can't " +
                "resolve the view fields, but ALSO speeds the player's own manual hand-work (shared method).");
            BoostMovement = Config.Bind("Factors", "BoostMovement", true,
                "Speed up farmhand walking between tiles (FarmhandView.get_Speed).");
            BoostEnergy = Config.Bind("Factors", "BoostEnergy", false,
                "Raise per-farmhand energy ceiling + refill amount so faster workers stay up longer " +
                "(FarmhandBuilding.get_MaxEnergy + IncreaseEnergy). No effect in conservative mode.");
            BoostRange = Config.Bind("Factors", "BoostRange", false,
                "Widen each farmhand's work area so one worker covers more tiles (FarmhandBuilding.get_Range).");
            MaxWorkRange = Config.Bind("Factors", "MaxWorkRange", 18,
                $"Target work-area size per dimension when BoostRange is on. Only ever expands, never shrinks. " +
                $"Clamped 3..{PermissionsBuilding_MaxRange}; in conservative mode capped at {Farmhand_MaxRange}.");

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
                "Log patch calls (throttled) + a farmhand work-commit counter so you can verify real throughput. Turn off once happy.");

            SpeedMultiplier.Value = ClampMultiplier(SpeedMultiplier.Value);

            Log.LogInfo($"Plugin {MyPluginInfo.PLUGIN_NAME} v{MyPluginInfo.PLUGIN_VERSION} ({MyPluginInfo.PLUGIN_GUID}) is loaded!");

            ApplyWorkThrottleBypass();
            PatchGameplay();
            ApplyIdleCutPatch();

            Log.LogInfo($"Patches applied. Farmhand x{SpeedMultiplier.Value}, " +
                        $"cap={(RespectAntiCheatCap.Value ? "ON" : "OFF")}, " +
                        $"work={(BoostWorkDuration.Value ? "view" : "-")}{(BoostWorkDurationGlobal.Value ? "+global" : "")}, " +
                        $"move={BoostMovement.Value}, energy={BoostEnergy.Value}, range={BoostRange.Value}, " +
                        $"idleCut={CutIdleTime.Value}, throttleBypass={BypassWorkThrottle.Value}. " +
                        $"Keys: Toggle={ToggleKey.Value}, Up={SpeedUpKey.Value}, Down={SpeedDownKey.Value}. " +
                        $"Currently {(Enabled.Value ? "ON" : "OFF")}.");

            AddComponent<HotkeyBehaviour>();
        }

        // ----------------------------------------------------------------------------------
        // Patch wiring
        // ----------------------------------------------------------------------------------
        private void PatchGameplay()
        {
            int patched = 0;

            // THE REAL throughput lever: multiply the server-side building tick so it actually works
            // tiles faster. View hooks below only keep the visuals in sync. Off in conservative mode.
            if (BoostWorkRate.Value && !RespectAntiCheatCap.Value &&
                PatchPrefix(typeof(FarmhandBuilding), "Tick", typeof(FarmhandTick_Patch), nameof(FarmhandTick_Patch.Prefix), true)) patched++;
            else if (!BoostWorkRate.Value) Log.LogInfo("Farmhand work-RATE boost disabled.");

            if (BoostWorkDuration.Value &&
                PatchPostfix(typeof(FarmhandView), "StartWorking", typeof(StartWorking_Patch), nameof(StartWorking_Patch.Postfix), true)) patched++;
            else if (!BoostWorkDuration.Value) Log.LogInfo("Farmhand work-duration boost (view) disabled.");

            if (BoostWorkDurationGlobal.Value &&
                PatchPostfix(typeof(GameGlobals.Game), "WorkDuration", typeof(WorkDurationGlobal_Patch), nameof(WorkDurationGlobal_Patch.Postfix), false)) patched++;

            // Movement boost goes on LocalFarmhandView.UpdateGoingToTile (the ACTUAL per-frame walk step).
            // RUNTIME-VERIFIED 2026-06-14: FarmhandView.get_Speed is NOT called for farmhand walking
            // ([move]=0 in testing; [walk] showed vanilla 0.6-1.9), so boosting get_Speed did nothing.
            // The `speed` arg of UpdateGoingToTile is the real lever.
            if (BoostMovement.Value &&
                PatchPrefix(typeof(LocalFarmhandView), "UpdateGoingToTile", typeof(FarmhandWalk_Patch), nameof(FarmhandWalk_Patch.Prefix), true)) patched++;
            else if (!BoostMovement.Value) Log.LogInfo("Farmhand movement boost disabled.");

            if (BoostEnergy.Value)
            {
                if (PatchPostfix(typeof(FarmhandBuilding), "get_MaxEnergy", typeof(MaxEnergy_Patch), nameof(MaxEnergy_Patch.Postfix), false)) patched++;
                if (PatchPrefix(typeof(FarmhandBuilding), "IncreaseEnergy", typeof(IncreaseEnergy_Patch), nameof(IncreaseEnergy_Patch.Prefix), false)) patched++;
            }
            else Log.LogInfo("Farmhand energy/uptime boost disabled.");

            if (BoostRange.Value &&
                PatchPostfix(typeof(FarmhandBuilding), "get_Range", typeof(Range_Patch), nameof(Range_Patch.Postfix), false)) patched++;
            else if (!BoostRange.Value) Log.LogInfo("Farmhand range boost disabled.");

            if (BypassWorkThrottle.Value &&
                PatchPostfix(typeof(Player), "CheckWorkThrottle", typeof(WorkThrottle_Patch), nameof(WorkThrottle_Patch.Postfix), false)) patched++;

            // Idle-cut: collapse the ~1s dwell between tiles (the dominant real-world throughput limiter).
            if (CutIdleTime.Value && !RespectAntiCheatCap.Value &&
                PatchPrefix(typeof(LocalFarmhandView), "UpdateIdle", typeof(CutIdle_Patch), nameof(CutIdle_Patch.Prefix), false)) patched++;
            else if (!CutIdleTime.Value) Log.LogInfo("Farmhand idle-cut disabled.");

            // Real per-tile commit path (authoritative): proves throughput, not just animation (discipline ①).
            if (DebugLog.Value &&
                PatchPostfix(typeof(FarmData), "TryPerformFarmhandWork", typeof(WorkCommitDiag_Patch), nameof(WorkCommitDiag_Patch.Postfix), false)) patched++;

            Log.LogInfo($"Harmony patches applied: {patched}.");
        }

        // Player.SkipWorkThrottle / WorkSpeedThrottle are public static bools (Player dump 22511/22520).
        // Shared with QoLMod through AppDomain data so one mod cannot lower the global
        // flag while another enabled mod still needs the bypass.
        internal static void ApplyWorkThrottleBypass()
        {
            // SkipWorkThrottle is the GAME's real bypass lever (disasm 0x74CDE0:
            // SkipWorkThrottle!=0 => CheckWorkThrottle returns TRUE = do-work). It must still
            // be lowerable when every owner turns off, hence the shared owner map instead of
            // per-mod blind writes.
            bool want = BypassWorkThrottle.Value && Enabled.Value && !RespectAntiCheatCap.Value;
            SharedWorkThrottleBypass.SetOwner(MyPluginInfo.PLUGIN_GUID, want, Log);
        }

        private static class SharedWorkThrottleBypass
        {
            private const string OwnersKey = "FarmTogether2.Mods.SkipWorkThrottleOwners";

            internal static void SetOwner(string owner, bool want, ManualLogSource log)
            {
                try
                {
                    Dictionary<string, bool> owners = GetOwners();
                    lock (owners)
                    {
                        if (want) owners[owner] = true;
                        else owners.Remove(owner);

                        bool sharedWant = owners.Count > 0;
                        Player.SkipWorkThrottle = sharedWant;
                        log.LogInfo($"[throttle] owner={owner} want={want}, Player.SkipWorkThrottle={Player.SkipWorkThrottle}, owners={owners.Count}");
                    }
                }
                catch (Exception e)
                {
                    log.LogWarning($"[throttle] Could not set Player.SkipWorkThrottle: {e.Message}");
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

            try
            {
                _workDurationMember ??= FloatMember.Resolve(typeof(FarmhandView), "workDuration");
                _workAnimDurationMember ??= FloatMember.Resolve(typeof(FarmhandView), "workAnimationDuration");

                if (!_workDurationMember.Resolved && !_workAnimDurationMember.Resolved)
                {
                    WarnWorkDurationOnce("could not resolve workDuration/workAnimationDuration on FarmhandView " +
                                         "(interop layout differs) — enable BoostWorkDurationGlobal as a fallback");
                    return;
                }

                float wdBefore = _workDurationMember.Resolved ? _workDurationMember.Get(view) : 0f;
                float waBefore = _workAnimDurationMember.Resolved ? _workAnimDurationMember.Get(view) : 0f;

                if (_workDurationMember.Resolved) _workDurationMember.Set(view, ScaleDownDuration(wdBefore, m));
                if (_workAnimDurationMember.Resolved) _workAnimDurationMember.Set(view, ScaleDownDuration(waBefore, m));

                if (DebugLog.Value)
                    DebugThrottled("startwork", $"[work] StartWorking via {_workDurationMember.Kind}: " +
                        $"workDuration {wdBefore:F3}->{ScaleDownDuration(wdBefore, m):F3}, " +
                        $"anim {waBefore:F3}->{ScaleDownDuration(waBefore, m):F3} (x{m})");
            }
            catch (Exception e)
            {
                WarnWorkDurationOnce(e.Message);
            }
        }

        private static void WarnWorkDurationOnce(string reason)
        {
            if (_warnedWorkDuration) return;
            _warnedWorkDuration = true;
            Log.LogWarning($"[work] Farmhand work-duration boost inactive: {reason}");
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
                    if (!_warnedIdleCut) { _warnedIdleCut = true; Log.LogWarning("[idle] could not resolve lastStateChangeTime; idle-cut inactive."); }
                    return;
                }
                _lastStateChangeMember.Set(view, _lastStateChangeMember.Get(view) - 5f);
            }
            catch (Exception e)
            {
                if (!_warnedIdleCut) { _warnedIdleCut = true; Log.LogWarning($"[idle] idle-cut inactive: {e.Message}"); }
            }
        }

        // ----------------------------------------------------------------------------------
        // Layer 3: RVA float patches for the inlined LocalFarmhandView idle/teleport consts.
        // ----------------------------------------------------------------------------------
        private void ApplyIdleCutPatch()
        {
            if (!CutIdleTime.Value)
            {
                Log.LogInfo("[idle] Idle/teleport RVA patch disabled.");
                return;
            }
            if (RespectAntiCheatCap.Value)
            {
                Log.LogInfo("[idle] Idle/teleport RVA patch skipped (RespectAntiCheatCap is true).");
                return;
            }

            try
            {
                IntPtr gameAssembly = FindModuleBase("GameAssembly.dll");
                if (gameAssembly == IntPtr.Zero)
                {
                    Log.LogWarning("[idle] GameAssembly.dll module not found.");
                    return;
                }

                TryPatchConst(gameAssembly, IdleTimeRva.Value, IdleTimeValue.Value, Vanilla_IdleTime, "IdleTime");
                TryPatchConst(gameAssembly, IdleTimeAfterWorkRva.Value, IdleTimeAfterWorkValue.Value, Vanilla_IdleTime_AfterWork, "IdleTime_AfterWork");
                TryPatchConst(gameAssembly, TeleportDistanceRva.Value, TeleportDistanceValue.Value, Vanilla_TeleportDistance, "TeleportDistance");
            }
            catch (Exception e)
            {
                Log.LogWarning($"[idle] Could not apply idle/teleport RVA patch: {e}");
            }
        }

        private static void TryPatchConst(IntPtr moduleBase, string rvaText, float replacement, float expectedOriginal, string label)
        {
            if (string.IsNullOrWhiteSpace(rvaText))
            {
                Log.LogInfo($"[idle] {label} RVA not set; skipping. Find the .rdata float RVA with Cpp2IL/IDA to enable.");
                return;
            }
            if (!TryParseRva(rvaText, out int rva))
            {
                Log.LogWarning($"[idle] {label} RVA '{rvaText}' is not a valid hex/decimal address; skipping.");
                return;
            }
            PatchFloat(moduleBase, rva, replacement, expectedOriginal, label);
        }

        private static bool TryParseRva(string text, out int rva)
        {
            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rva);
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out rva);
        }

        private static IntPtr FindModuleBase(string moduleName)
        {
            using Process process = Process.GetCurrentProcess();
            foreach (ProcessModule module in process.Modules)
            {
                if (string.Equals(module.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                    return module.BaseAddress;
            }
            return IntPtr.Zero;
        }

        private static void PatchFloat(IntPtr moduleBase, int rva, float replacement, float expectedOriginal, string label)
        {
            IntPtr address = IntPtr.Add(moduleBase, rva);
            byte[] currentBytes = new byte[sizeof(float)];
            Marshal.Copy(address, currentBytes, 0, currentBytes.Length);
            float current = BitConverter.ToSingle(currentBytes, 0);

            if (Math.Abs(current - replacement) < 0.000001f)
            {
                Log.LogInfo($"[idle] {label} already patched at RVA 0x{rva:X}: {current:F4}");
                return;
            }
            if (Math.Abs(current - expectedOriginal) > 0.01f)
            {
                Log.LogWarning($"[idle] {label} at RVA 0x{rva:X} expected {expectedOriginal:F4}, found {current:F4}. " +
                               $"WRONG RVA can corrupt code — NOT patching. Re-locate the address.");
                return;
            }

            byte[] replacementBytes = BitConverter.GetBytes(replacement);
            if (!VirtualProtect(address, (UIntPtr)replacementBytes.Length, PageExecuteReadWrite, out uint oldProtect))
                throw new InvalidOperationException($"VirtualProtect failed for {label} at RVA 0x{rva:X}");
            try
            {
                Marshal.Copy(replacementBytes, 0, address, replacementBytes.Length);
            }
            finally
            {
                VirtualProtect(address, (UIntPtr)replacementBytes.Length, oldProtect, out _);
            }
            Log.LogInfo($"[idle] Patched {label} at RVA 0x{rva:X}: {current:F4} -> {replacement:F4}");
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

        // ----------------------------------------------------------------------------------
        // Harmony patch helpers (mirrors QoLMod)
        // ----------------------------------------------------------------------------------
        private bool PatchPostfix(Type targetType, string targetName, Type patchType, string postfixName, bool required)
        {
            try
            {
                MethodInfo? target = FindMethod(targetType, targetName);
                MethodInfo? postfix = AccessTools.Method(patchType, postfixName);
                if (target == null || postfix == null)
                {
                    string message = $"Patch target missing: {targetType.FullName}.{targetName} -> {patchType.Name}.{postfixName}";
                    if (required) Log.LogError(message); else Log.LogWarning(message);
                    return false;
                }
                _harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Log.LogInfo($"Patched {targetType.Name}.{target.Name} with {patchType.Name}.{postfixName}");
                return true;
            }
            catch (Exception e)
            {
                string message = $"Patch failed: {targetType.FullName}.{targetName}: {e}";
                if (required) Log.LogError(message); else Log.LogWarning(message);
                return false;
            }
        }

        private bool PatchPrefix(Type targetType, string targetName, Type patchType, string prefixName, bool required)
        {
            try
            {
                MethodInfo? target = FindMethod(targetType, targetName);
                MethodInfo? prefix = AccessTools.Method(patchType, prefixName);
                if (target == null || prefix == null)
                {
                    string message = $"Patch target missing: {targetType.FullName}.{targetName} -> {patchType.Name}.{prefixName}";
                    if (required) Log.LogError(message); else Log.LogWarning(message);
                    return false;
                }
                _harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                Log.LogInfo($"Patched {targetType.Name}.{target.Name} with {patchType.Name}.{prefixName}");
                return true;
            }
            catch (Exception e)
            {
                string message = $"Patch failed: {targetType.FullName}.{targetName}: {e}";
                if (required) Log.LogError(message); else Log.LogWarning(message);
                return false;
            }
        }

        private static MethodInfo? FindMethod(Type targetType, string targetName)
        {
            MethodInfo? direct = AccessTools.Method(targetType, targetName);
            if (direct != null) return direct;

            string shortName = targetName.Contains(".")
                ? targetName.Substring(targetName.LastIndexOf('.') + 1)
                : targetName;

            foreach (MethodInfo method in AccessTools.GetDeclaredMethods(targetType))
            {
                if (method.Name == targetName || method.Name.EndsWith("." + shortName, StringComparison.Ordinal))
                    return method;
            }
            return null;
        }

        // ----------------------------------------------------------------------------------
        // Throttled debug logging
        // ----------------------------------------------------------------------------------
        private static readonly System.Collections.Generic.Dictionary<string, float> _lastLogAt =
            new System.Collections.Generic.Dictionary<string, float>();

        internal static void DebugThrottled(string key, string message)
        {
            if (!DebugLog.Value) return;
            float now = Time.realtimeSinceStartup;
            if (_lastLogAt.TryGetValue(key, out float last) && now - last < 1.0f) return;
            _lastLogAt[key] = now;
            Log.LogInfo(message);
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
                if (_prop != null) _prop.SetValue(instance, value);
                else _field?.SetValue(instance, value);
            }
        }
    }

    // === PRIMARY: farmhand-only per-tile work time (FarmhandView.StartWorking) ============
    internal static class StartWorking_Patch
    {
        internal static void Postfix(FarmhandView __instance)
        {
            Plugin.ScaleFarmhandWorkDuration(__instance);
        }
    }

    // === FALLBACK: shared work-duration source (also affects the player's manual hand-work) ==
    internal static class WorkDurationGlobal_Patch
    {
        internal static void Postfix(ref float __result, ref float animationDuration, bool usingVehicle)
        {
            if (!Plugin.Enabled.Value || usingVehicle) return;   // skip vehicle/tractor work
            float m = Plugin.CurrentMultiplier();
            if (m <= 1f) return;

            float before = __result;
            __result = Plugin.ScaleDownDuration(__result, m);
            animationDuration = Plugin.ScaleDownDuration(animationDuration, m);
            Plugin.DebugThrottled("workdur", $"[work] WorkDuration(global) {before:F3}->{__result:F3} (x{m})");
        }
    }

    // === Farmhand walking speed between tiles (LocalFarmhandView.UpdateGoingToTile) =======
    // The `speed` arg (positional __0) is the actual per-frame walk speed. Scaling it x mult is
    // the verified movement lever (get_Speed is never called for walking). Conservative mode clamps
    // to NpcSpeedMax (1.95). Boost runs whenever enabled; the [walk] line logs only under DebugLog.
    internal static class FarmhandWalk_Patch
    {
        internal static void Prefix(ref float __0)
        {
            if (!Plugin.Enabled.Value || !Plugin.BoostMovement.Value) return;
            float m = Plugin.CurrentMultiplier();
            if (m <= 1f) return;

            float before = __0;
            __0 *= m;
            if (Plugin.RespectAntiCheatCap.Value && __0 > Plugin.NpcSpeedMax)
                __0 = Plugin.NpcSpeedMax;
            Plugin.DebugThrottled("walk", $"[walk] Farmhand walk speed {before:F2}->{__0:F2} (x{m})");
        }
    }

    // === Per-farmhand energy ceiling (FarmhandBuilding.get_MaxEnergy) =====================
    internal static class MaxEnergy_Patch
    {
        internal static void Postfix(ref uint __result)
        {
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
    }

    // === Energy refill amount (FarmhandBuilding.IncreaseEnergy) ===========================
    internal static class IncreaseEnergy_Patch
    {
        internal static void Prefix(ref uint energy)
        {
            if (!Plugin.Enabled.Value || !Plugin.BoostEnergy.Value || Plugin.RespectAntiCheatCap.Value) return;
            float m = Plugin.CurrentMultiplier();
            if (m <= 1f) return;
            double boosted = energy * (double)m;
            energy = boosted >= uint.MaxValue ? uint.MaxValue : (uint)boosted;
        }
    }

    // === THE REAL throughput lever: farmhand building server tick (FarmhandBuilding.Tick) ==
    // The view layer (workDuration/walk/idle) is cosmetic — the authoritative harvest/plant cadence
    // is driven by the building's server Tick(ticksPassed). Multiplying ticksPassed makes the building
    // advance its work schedule ×mult faster => real ×mult throughput. (Drains energy ×mult too.)
    internal static class FarmhandTick_Patch
    {
        internal static void Prefix(ref uint ticksPassed)
        {
            if (!Plugin.Enabled.Value || !Plugin.BoostWorkRate.Value || Plugin.RespectAntiCheatCap.Value) return;
            float m = Plugin.CurrentMultiplier();
            if (m <= 1f || ticksPassed == 0u) return;
            double boosted = ticksPassed * (double)m;
            uint before = ticksPassed;
            ticksPassed = boosted >= uint.MaxValue ? uint.MaxValue : (uint)boosted;
            Plugin.DebugThrottled("tick", $"[tick] FarmhandBuilding.Tick ticksPassed {before}->{ticksPassed} (x{m})");
        }
    }

    // === Farmhand work-area reach (FarmhandBuilding.get_Range) ============================
    internal static class Range_Patch
    {
        internal static void Postfix(ref Int2 __result)
        {
            if (!Plugin.Enabled.Value || !Plugin.BoostRange.Value) return;

            int target = Plugin.MaxWorkRange.Value;
            int hardMax = Plugin.RespectAntiCheatCap.Value ? Plugin.Farmhand_MaxRange : Plugin.PermissionsBuilding_MaxRange;
            if (target < 3) target = 3;
            if (target > hardMax) target = hardMax;

            // Only ever expand, never shrink the player's configured area; never exceed the hard cap.
            if (__result.x < target) __result.x = target;
            if (__result.y < target) __result.y = target;
            if (__result.x > hardMax) __result.x = hardMax;
            if (__result.y > hardMax) __result.y = hardMax;
        }
    }

    // === Work-throttle bypass (Player.CheckWorkThrottle) ==================================
    internal static class WorkThrottle_Patch
    {
        internal static void Postfix(ref bool __result)
        {
            // DISASM-VERIFIED: CheckWorkThrottle TRUE = do-work / not throttled (0x74CDE0 + caller 0x751CFF).
            // Bypassing the throttle means forcing TRUE; the previous `__result = false` was inverted (forced
            // the THROTTLED value). Masked because the static SkipWorkThrottle flag is the real bypass and
            // suppresses the throttle so this rarely fires — direction corrected anyway.
            if (Plugin.Enabled.Value && Plugin.BypassWorkThrottle.Value && !Plugin.RespectAntiCheatCap.Value)
                __result = true;
        }
    }

    // === Idle-cut: collapse the ~1s dwell between tiles (LocalFarmhandView.UpdateIdle) =====
    internal static class CutIdle_Patch
    {
        internal static void Prefix(LocalFarmhandView __instance)
        {
            Plugin.SkipFarmhandIdle(__instance);
        }
    }

    // === Diagnostics only: count REAL per-tile farmhand work commits =====================
    // Targets FarmData.TryPerformFarmhandWork (the authoritative commit applied when a farmhand
    // reaches a tile), NOT FarmhandBuilding.Work (the building-interaction path, which does NOT
    // fire per auto-worked tile — confirmed by [commit]=0 while [work]=7 in an earlier session).
    // A rising [commit] count while you stand idle = real throughput up, not just faster animation.
    internal static class WorkCommitDiag_Patch
    {
        private static long _commits;

        internal static void Postfix(bool __result)
        {
            if (!Plugin.DebugLog.Value || !__result) return;
            _commits++;
            Plugin.DebugThrottled("commit", $"[commit] Farmhand committed real tile work (total {_commits}).");
        }
    }

    // === Diagnostics only: effective farmhand walk speed reaching the movement step ========
    // LocalFarmhandView.UpdateGoingToTile(float speed) is the actual per-frame walk step. Logging
    // the incoming speed (positional __0) confirms whether the get_Speed x mult boost reaches
    // movement: boosted ~3-8 vs vanilla NpcSpeed 0.75-1.95. Read-only; never modifies movement.
    internal static class WalkDiag_Patch
    {
        internal static void Prefix(float __0)
        {
            if (!Plugin.DebugLog.Value) return;
            Plugin.DebugThrottled("walk", $"[walk] farmhand walking, speed={__0:F2} " +
                                          $"(vanilla 0.75-1.95; boosted should be >2 at x{Plugin.CurrentMultiplier():F0}).");
        }
    }

    public class HotkeyBehaviour : MonoBehaviour
    {
        public HotkeyBehaviour(IntPtr ptr) : base(ptr) { }

        private float _popupUntil;
        private string _popupText = "";
        // Set once if IMGUI throws (e.g. "Method unstripping failed" after a game update) so we stop
        // re-throwing every frame the popup is visible. Mirrors AutoSellMod's OnGUI fail-safe.
        private static bool _guiUnsupported;

        private void Update()
        {
            if (Input.GetKeyDown(Plugin.ToggleKey.Value))
            {
                bool now = !Plugin.Enabled.Value;
                Plugin.Enabled.Value = now;
                Plugin.ApplyWorkThrottleBypass();
                Popup(now ? $"Farmhand Boost: ON  (x{Plugin.SpeedMultiplier.Value})" : "Farmhand Boost: OFF");
            }
            if (Input.GetKeyDown(Plugin.SpeedUpKey.Value)) AdjustMultiplier(+Plugin.MultiplierStep.Value);
            if (Input.GetKeyDown(Plugin.SpeedDownKey.Value)) AdjustMultiplier(-Plugin.MultiplierStep.Value);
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
            if (!Plugin.ShowTogglePopup.Value) return;
            if (Time.realtimeSinceStartup > _popupUntil) return;
            if (_guiUnsupported) return;
            try
            {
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
                Plugin.Log.LogWarning($"[farmhand] Toggle popup disabled this session: IMGUI unavailable " +
                                      $"({e.GetType().Name}: {e.Message}).");
            }
        }
    }
}
