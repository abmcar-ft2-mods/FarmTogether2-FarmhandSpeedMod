# Changelog

## 1.0.3

- Support Steam build `26706497` with updated runtime fingerprints.
- Rechecked every game method this plugin calls. `FarmhandView.lastStateChangeTime` is now a `double`; idle-cut still subtracts seconds and writes that type. The other called methods match build `24184988`.

## 1.0.2

- Support Steam build `24184988` with updated runtime fingerprints.
- Change whole-binary fingerprint mismatch from a global stop to a warning; API-level features continue, while optional RVA writes retain their target-level safety checks.

## 1.0.1

- Support Steam build `24069957` after verifying that the required interop API remains unchanged.
- Update the verified `GameAssembly.dll` fingerprint; keep the optional native RVA patches disabled by default.

## 1.0.0

- Initial standalone release.
- Enable work-tick, animation, movement, and idle-transition adjustments by default; keep energy, range, the shared global-duration fallback, and process-wide work-throttle bypass disabled by default.
- Keep process-wide `SkipWorkThrottle` behind an explicit opt-in and coordinate its ownership with compatible mods; do not patch `Player.CheckWorkThrottle` without a farmhand-only caller boundary.
- Refuse to patch game binaries whose SHA-256 fingerprints do not match Steam build `23821227`.
- Install all 11 required Harmony patches as one verified transaction, check each exact callback and direction, and reject any owner residue outside that set.
- Keep fractional work-tick carry per native building identity, and clear stale generations when a farmhand is removed or the current farm closes.
- Track the last duration pair written for each native farmhand view, so repeated `StartWorking` callbacks cannot divide an already-scaled pair again.
- Match the `Awake`-registered hotkey to `AddComponent` by native pointer, even when IL2CPP returns a different managed wrapper.
- Contain `Awake`, `Update`, `OnGUI`, and diagnostic logging failures at their Unity callback boundaries.
- Keep the deferred cleanup pump running after a hotkey `Update` failure, so a later Harmony callback failure still removes owned global state and patches automatically.
- Make partial load failure and unload cleanup retryable while still attempting every native, managed, subscription, accumulator, duration-ownership, and hotkey cleanup step; release the process singleton after a successful failed-load cleanup.
