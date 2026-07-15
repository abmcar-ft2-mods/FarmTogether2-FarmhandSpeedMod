using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace FarmTogether2.FarmhandSpeedMod
{
    internal static class RvaParser
    {
        internal static bool TryParse(string? text, out uint rva)
        {
            rva = 0u;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string trimmed = text.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                string digits = trimmed.Substring(2);
                return digits.Length != 0 &&
                       uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rva);
            }

            return uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out rva);
        }
    }

    internal static class NativeAddressRange
    {
        internal static bool Contains(uint moduleSize, uint rva, uint byteCount)
        {
            return (ulong)rva + byteCount <= moduleSize;
        }
    }

    internal interface IProtectedMemoryAccess
    {
        bool IsRangeValid(uint rva, uint byteCount);
        byte[] ReadBytes(uint rva, int byteCount);
        uint MakeWritable(uint rva, uint byteCount);
        void CopyBytes(uint rva, byte[] bytes);
        void RestoreProtection(uint rva, uint byteCount, uint protection);
    }

    internal readonly struct ProtectedWriteResult
    {
        internal ProtectedWriteResult(
            bool success,
            bool hasOriginalProtection,
            uint originalProtection,
            bool bytesRestoredAfterFailure,
            bool protectionRestored,
            string message)
        {
            Success = success;
            HasOriginalProtection = hasOriginalProtection;
            OriginalProtection = originalProtection;
            BytesRestoredAfterFailure = bytesRestoredAfterFailure;
            ProtectionRestored = protectionRestored;
            Message = message;
        }

        internal bool Success { get; }
        internal bool HasOriginalProtection { get; }
        internal uint OriginalProtection { get; }
        internal bool BytesRestoredAfterFailure { get; }
        internal bool ProtectionRestored { get; }
        internal string Message { get; }
    }

    internal readonly struct ProtectionRestoreResult
    {
        internal ProtectionRestoreResult(bool success, string message)
        {
            Success = success;
            Message = message;
        }

        internal bool Success { get; }
        internal string Message { get; }
    }

    internal static class ProtectedMemoryWriter
    {
        internal static ProtectedWriteResult Write(
            IProtectedMemoryAccess memory,
            uint rva,
            byte[] replacement,
            uint? originalProtectionToRestore = null)
        {
            if (memory == null) throw new ArgumentNullException(nameof(memory));
            if (replacement == null) throw new ArgumentNullException(nameof(replacement));
            if (replacement.Length == 0) throw new ArgumentException("Replacement cannot be empty.", nameof(replacement));

            uint byteCount = checked((uint)replacement.Length);
            if (!memory.IsRangeValid(rva, byteCount))
                throw new ArgumentOutOfRangeException(nameof(rva), "The write is outside the native module.");

            byte[] original = memory.ReadBytes(rva, replacement.Length);
            if (original.Length != replacement.Length)
                throw new InvalidOperationException("The native read returned an unexpected byte count.");

            uint originalProtection = 0u;
            bool hasOriginalProtection = false;
            bool bytesRestored = false;
            bool protectionRestored = false;
            try
            {
                uint observedProtection = memory.MakeWritable(rva, byteCount);
                originalProtection = originalProtectionToRestore ?? observedProtection;
                hasOriginalProtection = true;
                memory.CopyBytes(rva, replacement);
                memory.RestoreProtection(rva, byteCount, originalProtection);
                protectionRestored = true;
                return new ProtectedWriteResult(
                    true,
                    true,
                    originalProtection,
                    false,
                    true,
                    "Native bytes and page protection were updated.");
            }
            catch (Exception primary)
            {
                var failures = new List<Exception> { primary };

                if (hasOriginalProtection)
                {
                    // A failed restore normally leaves the page writable. Re-requesting write
                    // access also covers a copy failure after a partial write.
                    try { memory.MakeWritable(rva, byteCount); }
                    catch (Exception recoveryProtect) { failures.Add(recoveryProtect); }

                    try
                    {
                        memory.CopyBytes(rva, original);
                        bytesRestored = true;
                    }
                    catch (Exception rollback) { failures.Add(rollback); }

                    try
                    {
                        memory.RestoreProtection(rva, byteCount, originalProtection);
                        protectionRestored = true;
                    }
                    catch (Exception restore) { failures.Add(restore); }
                }

                return new ProtectedWriteResult(
                    false,
                    hasOriginalProtection,
                    originalProtection,
                    bytesRestored,
                    protectionRestored,
                    new AggregateException(
                        "Native write failed; byte and protection rollback were attempted.",
                        failures).ToString());
            }
        }

        internal static ProtectionRestoreResult RestoreProtection(
            IProtectedMemoryAccess memory,
            uint rva,
            uint byteCount,
            uint originalProtection)
        {
            if (memory == null) throw new ArgumentNullException(nameof(memory));
            if (!memory.IsRangeValid(rva, byteCount))
                return new ProtectionRestoreResult(false, "The protection range is outside the native module.");

            try
            {
                memory.RestoreProtection(rva, byteCount, originalProtection);
                return new ProtectionRestoreResult(true, "Original page protection was restored.");
            }
            catch (Exception error)
            {
                return new ProtectionRestoreResult(
                    false,
                    $"Could not restore original page protection: {error.GetType().Name}: {error.Message}");
            }
        }
    }

    internal interface INativeFloatMemory
    {
        bool IsRangeValid(uint rva, uint byteCount);
        byte[] ReadBytes(uint rva, int byteCount);
        ProtectedWriteResult WriteBytes(uint rva, byte[] bytes, uint? originalProtectionToRestore);
        ProtectionRestoreResult RetryRestoreProtection(uint rva, uint byteCount, uint originalProtection);
    }

    internal readonly struct NativeFloatPatchTarget
    {
        internal NativeFloatPatchTarget(uint rva, float expectedOriginal, string label)
        {
            Rva = rva;
            ExpectedOriginal = expectedOriginal;
            Label = label ?? throw new ArgumentNullException(nameof(label));
        }

        internal uint Rva { get; }
        internal float ExpectedOriginal { get; }
        internal string Label { get; }
    }

    internal readonly struct NativeFloatPatchResult
    {
        internal NativeFloatPatchResult(bool success, bool active, string message)
            : this(success, active, false, false, message)
        {
        }

        internal NativeFloatPatchResult(
            bool success,
            bool active,
            bool uncertain,
            bool hadExternalDrift,
            string message)
        {
            Success = success;
            Active = active;
            Uncertain = uncertain;
            HadExternalDrift = hadExternalDrift;
            Message = message;
        }

        internal bool Success { get; }
        internal bool Active { get; }
        internal bool Uncertain { get; }
        internal bool HadExternalDrift { get; }
        internal string Message { get; }
    }

    internal sealed class NativeFloatPatchSet
    {
        private const uint FloatByteCount = sizeof(float);
        private const float OriginalTolerance = 0.01f;

        private readonly INativeFloatMemory _memory;
        private readonly NativeFloatPatchTarget[] _targets;
        private NativeFloatTargetState[]? _states;

        private sealed class NativeFloatTargetState
        {
            internal NativeFloatTargetState(byte[] originalBytes)
            {
                OriginalBytes = (byte[])originalBytes.Clone();
            }

            internal byte[] OriginalBytes { get; }
            internal byte[]? AppliedBytes { get; set; }
            internal bool OwnsAppliedBytes { get; set; }
            internal bool HasOriginalProtection { get; set; }
            internal uint OriginalProtection { get; set; }
            internal bool ProtectionPending { get; set; }
        }

        internal NativeFloatPatchSet(INativeFloatMemory memory, params NativeFloatPatchTarget[] targets)
        {
            _memory = memory ?? throw new ArgumentNullException(nameof(memory));
            if (targets == null || targets.Length == 0)
                throw new ArgumentException("At least one native float target is required.", nameof(targets));
            _targets = (NativeFloatPatchTarget[])targets.Clone();
        }

        internal NativeFloatPatchResult Reconcile(bool enabled, params float[] desiredValues)
        {
            if (!enabled) return RestoreOriginals(reportCleanSuccess: true);
            if (desiredValues == null || desiredValues.Length != _targets.Length)
                throw new ArgumentException("Desired value count must match the target count.", nameof(desiredValues));

            for (int index = 0; index < desiredValues.Length; index++)
            {
                if (float.IsNaN(desiredValues[index]) || float.IsInfinity(desiredValues[index]))
                    return FailClosed($"{_targets[index].Label} replacement is not finite.");
            }

            if (!TryReadSnapshot(out byte[][] current, out string readFailure))
                return FailClosed(readFailure);

            if (_states == null)
            {
                for (int index = 0; index < _targets.Length; index++)
                {
                    float observed = BitConverter.ToSingle(current[index], 0);
                    if (float.IsNaN(observed) ||
                        Math.Abs(observed - _targets[index].ExpectedOriginal) > OriginalTolerance)
                    {
                        return new NativeFloatPatchResult(
                            false,
                            false,
                            $"{_targets[index].Label} at RVA 0x{_targets[index].Rva:X} expected " +
                            $"{_targets[index].ExpectedOriginal:F6}, found {observed:F6}; no native values were written.");
                    }
                }

                _states = CreateStates(current);
            }

            NativeFloatPatchResult protectionResult = RestorePendingProtections();
            if (!protectionResult.Success)
                return protectionResult;

            if (!TryReadSnapshot(out current, out readFailure))
                return FailClosed(readFailure);

            bool externalDrift = false;
            for (int index = 0; index < _targets.Length; index++)
            {
                NativeFloatTargetState state = _states![index];
                if (state.OwnsAppliedBytes)
                {
                    if (state.AppliedBytes != null && BytesEqual(current[index], state.AppliedBytes))
                        continue;

                    state.OwnsAppliedBytes = false;
                    if (!BytesEqual(current[index], state.OriginalBytes))
                        externalDrift = true;
                }
                else if (!BytesEqual(current[index], state.OriginalBytes))
                {
                    externalDrift = true;
                }
            }

            if (externalDrift)
                return FailClosed("Native values changed outside this plugin; external bytes were preserved.");

            byte[][] desired = new byte[desiredValues.Length][];
            for (int index = 0; index < desiredValues.Length; index++)
                desired[index] = BitConverter.GetBytes(desiredValues[index]);

            for (int index = 0; index < _targets.Length; index++)
            {
                NativeFloatTargetState state = _states![index];
                if (BytesEqual(current[index], desired[index]))
                {
                    if (!BytesEqual(desired[index], state.OriginalBytes))
                    {
                        state.AppliedBytes = (byte[])desired[index].Clone();
                        state.OwnsAppliedBytes = true;
                    }
                    continue;
                }

                ProtectedWriteResult write;
                try
                {
                    write = _memory.WriteBytes(
                        _targets[index].Rva,
                        desired[index],
                        state.HasOriginalProtection ? state.OriginalProtection : null);
                }
                catch (Exception error)
                {
                    return FailClosed(
                        $"{_targets[index].Label} write threw {error.GetType().Name}: {error.Message}");
                }

                CaptureProtectionState(state, write);
                RefreshOwnershipAfterWrite(index, desired[index]);
                if (!write.Success)
                {
                    NativeFloatPatchResult restored = RestoreOriginals(reportCleanSuccess: false);
                    return new NativeFloatPatchResult(
                        false,
                        restored.Active,
                        restored.Uncertain,
                        restored.HadExternalDrift,
                        $"Native patch write failed and rollback was attempted: {write.Message} {restored.Message}");
                }
            }

            bool active = HasOwnedBytesOrPendingProtection();
            return new NativeFloatPatchResult(
                true,
                active,
                false,
                false,
                active ? "All native float patches are active." : "Native values already matched their originals.");
        }

        private NativeFloatPatchResult FailClosed(string reason)
        {
            if (_states == null)
                return new NativeFloatPatchResult(false, false, reason);

            NativeFloatPatchResult restored = RestoreOriginals(reportCleanSuccess: false);
            return new NativeFloatPatchResult(
                false,
                restored.Active,
                restored.Uncertain,
                restored.HadExternalDrift,
                $"{reason} {restored.Message}");
        }

        private NativeFloatPatchResult RestoreOriginals(bool reportCleanSuccess)
        {
            if (_states == null)
                return new NativeFloatPatchResult(true, false, "Native float patches are inactive.");

            var failures = new List<string>();
            bool hadExternalDrift = false;

            for (int index = 0; index < _targets.Length; index++)
            {
                NativeFloatTargetState state = _states[index];
                byte[] current;
                try
                {
                    if (!_memory.IsRangeValid(_targets[index].Rva, FloatByteCount))
                    {
                        failures.Add($"{_targets[index].Label} range is outside GameAssembly.dll.");
                        continue;
                    }
                    current = _memory.ReadBytes(_targets[index].Rva, checked((int)FloatByteCount));
                    if (current.Length != FloatByteCount)
                        throw new InvalidOperationException("The native read returned an unexpected byte count.");
                }
                catch (Exception error)
                {
                    failures.Add($"{_targets[index].Label} could not be read: {error.Message}");
                    continue;
                }

                if (state.OwnsAppliedBytes)
                {
                    if (state.AppliedBytes != null && BytesEqual(current, state.AppliedBytes))
                    {
                        try
                        {
                            ProtectedWriteResult write = _memory.WriteBytes(
                                _targets[index].Rva,
                                state.OriginalBytes,
                                state.HasOriginalProtection ? state.OriginalProtection : null);
                            CaptureProtectionState(state, write);
                            RefreshOwnershipAfterWrite(index, state.OriginalBytes);
                            if (!write.Success) failures.Add(write.Message);
                        }
                        catch (Exception error)
                        {
                            failures.Add($"{_targets[index].Label} restore threw {error.GetType().Name}: {error.Message}");
                        }
                    }
                    else if (BytesEqual(current, state.OriginalBytes))
                    {
                        state.OwnsAppliedBytes = false;
                        state.AppliedBytes = null;
                    }
                    else
                    {
                        state.OwnsAppliedBytes = false;
                        state.AppliedBytes = null;
                        hadExternalDrift = true;
                    }
                }
                else if (!BytesEqual(current, state.OriginalBytes))
                {
                    // The plugin no longer owns these bytes. Preserve another writer's value.
                    hadExternalDrift = true;
                }
            }

            NativeFloatPatchResult protectionResult = RestorePendingProtections();
            if (!protectionResult.Success)
                failures.Add(protectionResult.Message);

            bool active = HasOwnedBytesOrPendingProtection();
            bool uncertain = HasPendingProtection() || failures.Count != 0 && active;
            if (!active && !uncertain)
                _states = null;

            bool success = failures.Count == 0;
            string message;
            if (active || uncertain)
                message = $"Native cleanup remains active or uncertain after {failures.Count} error(s); " +
                          $"cleanup can be retried. {string.Join(" | ", failures)}";
            else if (hadExternalDrift)
                message = "Owned native bytes were restored; external byte drift was preserved.";
            else if (success)
                message = reportCleanSuccess
                    ? "All original native float bytes and protections were restored."
                    : "Rollback restored all original native float bytes and protections.";
            else
                message = $"Native cleanup reached an inactive state after {failures.Count} error(s): " +
                          string.Join(" | ", failures);

            return new NativeFloatPatchResult(success, active, uncertain, hadExternalDrift, message);
        }

        private NativeFloatPatchResult RestorePendingProtections()
        {
            if (_states == null)
                return new NativeFloatPatchResult(true, false, "No native protections need restoration.");

            var failures = new List<string>();
            for (int index = 0; index < _states.Length; index++)
            {
                NativeFloatTargetState state = _states[index];
                if (!state.ProtectionPending) continue;
                if (!state.HasOriginalProtection)
                {
                    failures.Add($"{_targets[index].Label} has unknown original page protection.");
                    continue;
                }

                ProtectionRestoreResult result = _memory.RetryRestoreProtection(
                    _targets[index].Rva,
                    FloatByteCount,
                    state.OriginalProtection);
                if (result.Success)
                    state.ProtectionPending = false;
                else
                    failures.Add($"{_targets[index].Label}: {result.Message}");
            }

            if (failures.Count == 0)
                return new NativeFloatPatchResult(true, HasOwnedBytesOrPendingProtection(), "Original native protections are synchronized.");

            return new NativeFloatPatchResult(
                false,
                true,
                true,
                false,
                $"Could not restore {failures.Count} native page protection(s): {string.Join(" | ", failures)}");
        }

        private void CaptureProtectionState(NativeFloatTargetState state, ProtectedWriteResult write)
        {
            if (!write.HasOriginalProtection)
                return;

            if (!state.HasOriginalProtection)
            {
                state.HasOriginalProtection = true;
                state.OriginalProtection = write.OriginalProtection;
            }
            state.ProtectionPending = !write.ProtectionRestored;
        }

        private void RefreshOwnershipAfterWrite(int index, byte[] attemptedBytes)
        {
            NativeFloatTargetState state = _states![index];
            try
            {
                byte[] finalBytes = _memory.ReadBytes(_targets[index].Rva, checked((int)FloatByteCount));
                if (BytesEqual(finalBytes, attemptedBytes) && !BytesEqual(attemptedBytes, state.OriginalBytes))
                {
                    state.AppliedBytes = (byte[])attemptedBytes.Clone();
                    state.OwnsAppliedBytes = true;
                }
                else if (BytesEqual(finalBytes, state.OriginalBytes))
                {
                    state.AppliedBytes = null;
                    state.OwnsAppliedBytes = false;
                }
                else if (state.AppliedBytes != null && BytesEqual(finalBytes, state.AppliedBytes))
                {
                    state.OwnsAppliedBytes = true;
                }
                else
                {
                    state.AppliedBytes = null;
                    state.OwnsAppliedBytes = false;
                }
            }
            catch
            {
                // A read failure leaves ownership uncertain. Retain the attempted bytes so cleanup
                // stays fail-closed and can retry once native memory is readable again.
                state.AppliedBytes = (byte[])attemptedBytes.Clone();
                state.OwnsAppliedBytes = true;
            }
        }

        private bool HasOwnedBytesOrPendingProtection()
        {
            if (_states == null) return false;
            for (int index = 0; index < _states.Length; index++)
            {
                if (_states[index].OwnsAppliedBytes || _states[index].ProtectionPending)
                    return true;
            }
            return false;
        }

        private bool HasPendingProtection()
        {
            if (_states == null) return false;
            for (int index = 0; index < _states.Length; index++)
            {
                if (_states[index].ProtectionPending) return true;
            }
            return false;
        }

        private bool TryReadSnapshot(out byte[][] values, out string failure)
        {
            values = Array.Empty<byte[]>();
            string? invalidRange = null;
            for (int index = 0; index < _targets.Length; index++)
            {
                if (!_memory.IsRangeValid(_targets[index].Rva, FloatByteCount) && invalidRange == null)
                {
                    invalidRange =
                        $"{_targets[index].Label} range [0x{_targets[index].Rva:X}, " +
                        $"0x{((ulong)_targets[index].Rva + FloatByteCount):X}) is outside GameAssembly.dll.";
                }
            }

            if (invalidRange != null)
            {
                failure = invalidRange;
                return false;
            }

            try
            {
                values = new byte[_targets.Length][];
                for (int index = 0; index < _targets.Length; index++)
                {
                    values[index] = _memory.ReadBytes(_targets[index].Rva, checked((int)FloatByteCount));
                    if (values[index].Length != FloatByteCount)
                        throw new InvalidOperationException("The native read returned an unexpected byte count.");
                }

                failure = string.Empty;
                return true;
            }
            catch (Exception error)
            {
                values = Array.Empty<byte[]>();
                failure = $"Could not read native float bytes: {error.Message}";
                return false;
            }
        }

        private static NativeFloatTargetState[] CreateStates(byte[][] originals)
        {
            var states = new NativeFloatTargetState[originals.Length];
            for (int index = 0; index < originals.Length; index++)
                states[index] = new NativeFloatTargetState(originals[index]);
            return states;
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index]) return false;
            }

            return true;
        }
    }

    internal readonly struct ManagedPatchResult
    {
        internal ManagedPatchResult(bool success, string message)
        {
            Success = success;
            Message = message;
        }

        internal bool Success { get; }
        internal string Message { get; }
    }

    internal static class RuntimePatchGate
    {
        private static int _active;

        internal static bool IsActive => Volatile.Read(ref _active) == 1;

        internal static void SetActive(bool active) =>
            Interlocked.Exchange(ref _active, active ? 1 : 0);
    }

    internal enum SingleInstanceAcquireResult
    {
        Acquired,
        AlreadyOwnedByCaller,
        AnotherInstanceActive,
    }

    internal sealed class SingleInstanceGuard<TInstance>
        where TInstance : class
    {
        private readonly object _lock = new object();
        private TInstance? _current;

        internal SingleInstanceAcquireResult TryAcquire(TInstance instance)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));

            lock (_lock)
            {
                if (_current == null)
                {
                    _current = instance;
                    return SingleInstanceAcquireResult.Acquired;
                }

                return ReferenceEquals(_current, instance)
                    ? SingleInstanceAcquireResult.AlreadyOwnedByCaller
                    : SingleInstanceAcquireResult.AnotherInstanceActive;
            }
        }

        internal TInstance? Current
        {
            get
            {
                lock (_lock) return _current;
            }
        }

        internal bool IsOwner(TInstance instance)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));
            lock (_lock) return ReferenceEquals(_current, instance);
        }

        internal bool Release(TInstance instance)
        {
            if (instance == null) throw new ArgumentNullException(nameof(instance));

            lock (_lock)
            {
                if (!ReferenceEquals(_current, instance)) return false;
                _current = null;
                return true;
            }
        }
    }

    internal enum OwnedComponentRegistrationResult
    {
        Registered,
        AlreadyRegistered,
        RejectedNoCreationPending,
        RejectedWrongOwner,
        RejectedDifferentComponent,
    }

    internal enum OwnedComponentCompletionResult
    {
        Completed,
        RejectedNoCreationPending,
        RejectedWrongOwner,
        MissingRegistration,
        ReturnedDifferentComponent,
    }

    internal sealed class OwnedComponentRegistration<TOwner, TComponent>
        where TOwner : class
        where TComponent : class
    {
        private readonly object _lock = new object();
        private TOwner? _pendingOwner;
        private TOwner? _registeredOwner;
        private TComponent? _registeredComponent;

        internal bool BeginCreation(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));

            lock (_lock)
            {
                if (_pendingOwner != null || _registeredComponent != null) return false;
                _pendingOwner = owner;
                return true;
            }
        }

        internal OwnedComponentRegistrationResult TryRegister(TOwner owner, TComponent component)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (component == null) throw new ArgumentNullException(nameof(component));

            lock (_lock)
            {
                if (_pendingOwner == null)
                    return OwnedComponentRegistrationResult.RejectedNoCreationPending;
                if (!ReferenceEquals(_pendingOwner, owner))
                    return OwnedComponentRegistrationResult.RejectedWrongOwner;

                if (_registeredComponent == null)
                {
                    _registeredOwner = owner;
                    _registeredComponent = component;
                    return OwnedComponentRegistrationResult.Registered;
                }

                return ReferenceEquals(_registeredOwner, owner) &&
                       ReferenceEquals(_registeredComponent, component)
                    ? OwnedComponentRegistrationResult.AlreadyRegistered
                    : OwnedComponentRegistrationResult.RejectedDifferentComponent;
            }
        }

        internal OwnedComponentCompletionResult CompleteCreation(
            TOwner owner,
            TComponent returnedComponent,
            Func<TComponent, TComponent, bool>? sameComponent = null)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (returnedComponent == null) throw new ArgumentNullException(nameof(returnedComponent));

            lock (_lock)
            {
                if (_pendingOwner == null)
                    return OwnedComponentCompletionResult.RejectedNoCreationPending;
                if (!ReferenceEquals(_pendingOwner, owner))
                    return OwnedComponentCompletionResult.RejectedWrongOwner;

                _pendingOwner = null;
                if (_registeredComponent == null)
                    return OwnedComponentCompletionResult.MissingRegistration;

                bool componentMatches = ReferenceEquals(_registeredComponent, returnedComponent) ||
                    (sameComponent != null && sameComponent(_registeredComponent, returnedComponent));
                return ReferenceEquals(_registeredOwner, owner) && componentMatches
                    ? OwnedComponentCompletionResult.Completed
                    : OwnedComponentCompletionResult.ReturnedDifferentComponent;
            }
        }

        internal bool CancelCreation(TOwner owner)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));

            lock (_lock)
            {
                if (!ReferenceEquals(_pendingOwner, owner)) return false;
                _pendingOwner = null;
                return true;
            }
        }

        internal TComponent? Current
        {
            get
            {
                lock (_lock) return _registeredComponent;
            }
        }

        internal bool TryClear(TOwner owner, TComponent component)
        {
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (component == null) throw new ArgumentNullException(nameof(component));

            lock (_lock)
            {
                if (!ReferenceEquals(_registeredOwner, owner) ||
                    !ReferenceEquals(_registeredComponent, component))
                    return false;

                _registeredOwner = null;
                _registeredComponent = null;
                return true;
            }
        }
    }

    internal readonly struct CleanupStepResult
    {
        internal CleanupStepResult(bool success, string message)
        {
            Success = success;
            Message = message ?? throw new ArgumentNullException(nameof(message));
        }

        internal bool Success { get; }
        internal string Message { get; }

        internal static CleanupStepResult Completed(string message) => new CleanupStepResult(true, message);
        internal static CleanupStepResult Failed(string message) => new CleanupStepResult(false, message);
    }

    internal sealed class CleanupStep
    {
        internal CleanupStep(string name, Func<CleanupStepResult> execute)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Execute = execute ?? throw new ArgumentNullException(nameof(execute));
        }

        internal string Name { get; }
        internal Func<CleanupStepResult> Execute { get; }
    }

    internal readonly struct CleanupTransactionResult
    {
        internal CleanupTransactionResult(bool success, string[] failures)
        {
            Success = success;
            Failures = failures ?? throw new ArgumentNullException(nameof(failures));
        }

        internal bool Success { get; }
        internal IReadOnlyList<string> Failures { get; }
        internal string Message => Success
            ? "Every cleanup step completed."
            : string.Join(" | ", Failures);
    }

    internal static class CleanupTransaction
    {
        internal static CleanupTransactionResult Run(params CleanupStep[] steps)
        {
            if (steps == null) throw new ArgumentNullException(nameof(steps));

            var failures = new List<string>();
            for (int index = 0; index < steps.Length; index++)
            {
                CleanupStep step = steps[index]
                    ?? throw new ArgumentException($"Cleanup step {index} is null.", nameof(steps));
                try
                {
                    CleanupStepResult result = step.Execute();
                    if (!result.Success)
                        failures.Add($"{step.Name}: {result.Message}");
                }
                catch (Exception error)
                {
                    failures.Add($"{step.Name}: {error.GetType().Name}: {error.Message}");
                }
            }

            return new CleanupTransactionResult(failures.Count == 0, failures.ToArray());
        }
    }

    internal sealed class RuntimeFailureLatch
    {
        private readonly object _lock = new object();
        private string? _reason;

        internal bool NeedsCleanup
        {
            get
            {
                lock (_lock) return _reason != null;
            }
        }

        internal string Reason
        {
            get
            {
                lock (_lock) return _reason ?? "runtime cleanup requested";
            }
        }

        internal void Mark(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("A cleanup reason is required.", nameof(reason));
            lock (_lock) _reason ??= reason;
        }

        internal void Clear()
        {
            lock (_lock) _reason = null;
        }
    }

    internal sealed class ManagedPatchLifecycle
    {
        internal bool IsReady { get; private set; }

        internal ManagedPatchResult Activate<TPatch>(
            IReadOnlyList<TPatch> requiredPatches,
            Action<TPatch> applyPatch,
            Action unpatchSelf,
            Func<TPatch, bool> hasOwner,
            Action<bool> setRuntimeActive,
            Action<bool> setOwner,
            bool wantsOwner)
        {
            if (requiredPatches == null) throw new ArgumentNullException(nameof(requiredPatches));
            if (applyPatch == null) throw new ArgumentNullException(nameof(applyPatch));
            if (unpatchSelf == null) throw new ArgumentNullException(nameof(unpatchSelf));
            if (hasOwner == null) throw new ArgumentNullException(nameof(hasOwner));
            if (setRuntimeActive == null) throw new ArgumentNullException(nameof(setRuntimeActive));
            if (setOwner == null) throw new ArgumentNullException(nameof(setOwner));

            IsReady = false;
            var cleanupFailures = new List<Exception>();
            try { setRuntimeActive(false); }
            catch (Exception cleanupFailure) { cleanupFailures.Add(cleanupFailure); }
            try { setOwner(false); }
            catch (Exception cleanupFailure) { cleanupFailures.Add(cleanupFailure); }
            try { unpatchSelf(); }
            catch (Exception cleanupFailure) { cleanupFailures.Add(cleanupFailure); }
            VerifyOwners(requiredPatches, hasOwner, expected: false, cleanupFailures, "pre-apply cleanup");
            if (cleanupFailures.Count != 0)
            {
                return new ManagedPatchResult(
                    false,
                    new AggregateException(
                        "Could not establish an owner-free state before patching.",
                        cleanupFailures).ToString());
            }

            Exception? patchFailure = null;
            try
            {
                for (int index = 0; index < requiredPatches.Count; index++)
                    applyPatch(requiredPatches[index]);

                var verificationFailures = new List<Exception>();
                VerifyOwners(requiredPatches, hasOwner, expected: true, verificationFailures, "post-apply verification");
                if (verificationFailures.Count != 0)
                    throw new AggregateException("Not every required target has this Harmony owner.", verificationFailures);

                setOwner(wantsOwner);
                setRuntimeActive(true);
            }
            catch (Exception error)
            {
                patchFailure = error;
            }

            if (patchFailure != null)
            {
                var failures = new List<Exception> { patchFailure };
                try { setRuntimeActive(false); }
                catch (Exception rollback) { failures.Add(rollback); }
                try { unpatchSelf(); }
                catch (Exception rollback) { failures.Add(rollback); }
                VerifyOwners(requiredPatches, hasOwner, expected: false, failures, "rollback verification");
                try { setOwner(false); }
                catch (Exception release) { failures.Add(release); }
                return new ManagedPatchResult(
                    false,
                    new AggregateException("Required Harmony patch transaction failed.", failures).ToString());
            }

            IsReady = true;
            return new ManagedPatchResult(
                true,
                "Every required Harmony target has this owner and the runtime gate is active.");
        }

        internal ManagedPatchResult ReconcileOwner(bool wantsOwner, Action<bool> setOwner)
        {
            if (setOwner == null) throw new ArgumentNullException(nameof(setOwner));
            try
            {
                setOwner(IsReady && wantsOwner);
                return new ManagedPatchResult(true, "Work-throttle owner state is synchronized.");
            }
            catch (Exception error)
            {
                return new ManagedPatchResult(false, $"Could not synchronize work-throttle ownership: {error}");
            }
        }

        internal ManagedPatchResult Deactivate<TPatch>(
            IReadOnlyList<TPatch> requiredPatches,
            Action unpatchSelf,
            Func<TPatch, bool> hasOwner,
            Action<bool> setRuntimeActive,
            Action<bool> setOwner)
        {
            if (requiredPatches == null) throw new ArgumentNullException(nameof(requiredPatches));
            if (unpatchSelf == null) throw new ArgumentNullException(nameof(unpatchSelf));
            if (hasOwner == null) throw new ArgumentNullException(nameof(hasOwner));
            if (setRuntimeActive == null) throw new ArgumentNullException(nameof(setRuntimeActive));
            if (setOwner == null) throw new ArgumentNullException(nameof(setOwner));

            IsReady = false;
            var failures = new List<Exception>();
            try { setRuntimeActive(false); }
            catch (Exception error) { failures.Add(error); }
            try { setOwner(false); }
            catch (Exception error) { failures.Add(error); }
            try { unpatchSelf(); }
            catch (Exception error) { failures.Add(error); }
            VerifyOwners(requiredPatches, hasOwner, expected: false, failures, "unload verification");

            return failures.Count == 0
                ? new ManagedPatchResult(true, "Harmony owners, runtime gate, and work-throttle ownership are inactive.")
                : new ManagedPatchResult(false, new AggregateException("Managed patch cleanup failed.", failures).ToString());
        }

        private static void VerifyOwners<TPatch>(
            IReadOnlyList<TPatch> requiredPatches,
            Func<TPatch, bool> hasOwner,
            bool expected,
            List<Exception> failures,
            string operation)
        {
            for (int index = 0; index < requiredPatches.Count; index++)
            {
                try
                {
                    bool actual = hasOwner(requiredPatches[index]);
                    if (actual != expected)
                    {
                        failures.Add(new InvalidOperationException(
                            $"Harmony owner mismatch at required target {index} during {operation}: " +
                            $"expected {expected}, observed {actual}."));
                    }
                }
                catch (Exception error)
                {
                    failures.Add(new InvalidOperationException(
                        $"Could not inspect required Harmony target {index} during {operation}.",
                        error));
                }
            }
        }
    }

    internal static class SharedOwnerTransaction
    {
        internal static bool TrySetOwner(
            IDictionary<string, bool> owners,
            string owner,
            bool want,
            Action<bool> writeSharedState,
            out bool sharedWant,
            out string failure)
        {
            if (owners == null) throw new ArgumentNullException(nameof(owners));
            if (owner == null) throw new ArgumentNullException(nameof(owner));
            if (writeSharedState == null) throw new ArgumentNullException(nameof(writeSharedState));

            bool hadOwner = owners.TryGetValue(owner, out bool previousOwnerValue);
            bool previousSharedWant = owners.Count > 0;

            if (want) owners[owner] = true;
            else owners.Remove(owner);
            sharedWant = owners.Count > 0;

            try
            {
                writeSharedState(sharedWant);
                failure = string.Empty;
                return true;
            }
            catch (Exception primary)
            {
                if (hadOwner) owners[owner] = previousOwnerValue;
                else owners.Remove(owner);
                sharedWant = previousSharedWant;

                try
                {
                    writeSharedState(previousSharedWant);
                    failure = $"Shared-state write failed and membership was rolled back: {primary.Message}";
                }
                catch (Exception rollback)
                {
                    failure = new AggregateException(
                        "Shared-state write failed; membership rollback succeeded but shared-state rollback failed.",
                        primary,
                        rollback).Message;
                }
                return false;
            }
        }
    }

    internal static class FarmhandRuntimePolicy
    {
        internal static bool ShouldOwnThrottle(
            bool enabled,
            bool bypassWorkThrottle,
            bool respectAntiCheatCap,
            bool harmonyReady)
        {
            return harmonyReady && enabled && bypassWorkThrottle && !respectAntiCheatCap;
        }

        internal static bool ShouldApplyNativeIdlePatch(
            bool enabled,
            bool cutIdleTime,
            bool respectAntiCheatCap,
            bool harmonyReady)
        {
            return harmonyReady && enabled && cutIdleTime && !respectAntiCheatCap;
        }
    }

    internal sealed class FractionalTickAccumulator
    {
        private readonly object _lock = new object();
        private bool _hasMultiplier;
        private float _multiplier;
        private double _remainder;

        internal uint Scale(uint ticks, float multiplier)
        {
            lock (_lock)
            {
                if (float.IsNaN(multiplier) || float.IsInfinity(multiplier) || multiplier <= 1f)
                {
                    ResetUnsafe();
                    return ticks;
                }

                if (!_hasMultiplier || multiplier != _multiplier)
                {
                    _hasMultiplier = true;
                    _multiplier = multiplier;
                    _remainder = 0d;
                }

                double scaled = ticks * (double)multiplier + _remainder;
                if (scaled >= uint.MaxValue)
                {
                    _remainder = 0d;
                    return uint.MaxValue;
                }

                uint wholeTicks = (uint)Math.Floor(scaled);
                _remainder = scaled - wholeTicks;
                return wholeTicks;
            }
        }

        internal void Reset()
        {
            lock (_lock) ResetUnsafe();
        }

        private void ResetUnsafe()
        {
            _hasMultiplier = false;
            _multiplier = 0f;
            _remainder = 0d;
        }
    }

    internal sealed class NativeIdentityFractionalTickAccumulators
    {
        private sealed class Entry
        {
            internal Entry(uint buildingId, long generation)
            {
                BuildingId = buildingId;
                Generation = generation;
                Accumulator = new FractionalTickAccumulator();
            }

            internal uint BuildingId { get; }
            internal long Generation { get; }
            internal FractionalTickAccumulator Accumulator { get; }
        }

        private readonly object _lock = new object();
        private readonly Dictionary<IntPtr, Entry> _accumulators = new Dictionary<IntPtr, Entry>();
        private long _nextGeneration;

        internal uint Scale(IntPtr pointer, uint buildingId, uint ticks, float multiplier)
        {
            if (pointer == IntPtr.Zero) throw new ArgumentException("Native identity pointer cannot be zero.", nameof(pointer));

            lock (_lock)
            {
                if (!_accumulators.TryGetValue(pointer, out Entry? entry) || entry.BuildingId != buildingId)
                {
                    entry = new Entry(buildingId, checked(++_nextGeneration));
                    _accumulators[pointer] = entry;
                }

                return entry.Accumulator.Scale(ticks, multiplier);
            }
        }

        internal bool Remove(IntPtr pointer, uint buildingId)
        {
            if (pointer == IntPtr.Zero) return false;

            lock (_lock)
            {
                if (!_accumulators.TryGetValue(pointer, out Entry? entry) || entry.BuildingId != buildingId)
                    return false;
                return _accumulators.Remove(pointer);
            }
        }

        internal void Reset()
        {
            lock (_lock) _accumulators.Clear();
        }
    }

    internal readonly struct FloatPair
    {
        internal FloatPair(float first, float second)
        {
            First = first;
            Second = second;
        }

        internal float First { get; }
        internal float Second { get; }

        internal bool EqualsExact(FloatPair other)
        {
            return First.Equals(other.First) && Second.Equals(other.Second);
        }
    }

    internal readonly struct NativeObjectIdentity : IEquatable<NativeObjectIdentity>
    {
        internal NativeObjectIdentity(IntPtr pointer, int instanceId)
        {
            if (pointer == IntPtr.Zero)
                throw new ArgumentOutOfRangeException(nameof(pointer));

            Pointer = pointer;
            InstanceId = instanceId;
        }

        internal IntPtr Pointer { get; }
        internal int InstanceId { get; }

        public bool Equals(NativeObjectIdentity other)
        {
            return Pointer == other.Pointer && InstanceId == other.InstanceId;
        }

        public override bool Equals(object? obj)
        {
            return obj is NativeObjectIdentity other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(Pointer, InstanceId);
        }
    }

    internal sealed class WorkDurationOwnershipTracker<TKey>
        where TKey : notnull
    {
        private readonly object _lock = new object();
        private readonly Dictionary<TKey, FloatPair> _applied = new Dictionary<TKey, FloatPair>();

        internal bool ShouldScale(TKey identity, FloatPair current)
        {
            lock (_lock)
            {
                if (_applied.TryGetValue(identity, out FloatPair applied))
                {
                    if (applied.EqualsExact(current))
                        return false;

                    _applied.Remove(identity);
                }

                return true;
            }
        }

        internal void Record(TKey identity, FloatPair applied)
        {
            lock (_lock)
            {
                _applied[identity] = applied;
            }
        }

        internal void Reset()
        {
            lock (_lock)
            {
                _applied.Clear();
            }
        }
    }

    internal static class WorkDurationScaling
    {
        internal static bool TryScale(
            bool workDurationResolved,
            bool animationDurationResolved,
            FloatPair current,
            float multiplier,
            float minimum,
            out FloatPair scaled)
        {
            scaled = current;
            if (!workDurationResolved || !animationDurationResolved) return false;

            scaled = new FloatPair(
                ScaleValue(current.First, multiplier, minimum),
                ScaleValue(current.Second, multiplier, minimum));
            return true;
        }

        private static float ScaleValue(float value, float multiplier, float minimum)
        {
            if (value <= 0f || multiplier <= 1f) return value;
            float result = value / multiplier;
            return result < minimum ? minimum : result;
        }
    }

    internal sealed class FloatPairRollbackException : AggregateException
    {
        internal FloatPairRollbackException(IEnumerable<Exception> failures)
            : base("Float-pair write and rollback failed.", failures)
        {
        }
    }

    internal static class FloatPairTransaction
    {
        internal static void Write(
            FloatPair current,
            FloatPair target,
            Action<float> writeFirst,
            Action<float> writeSecond)
        {
            if (writeFirst == null) throw new ArgumentNullException(nameof(writeFirst));
            if (writeSecond == null) throw new ArgumentNullException(nameof(writeSecond));

            bool firstAttempted = false;
            bool secondAttempted = false;
            try
            {
                firstAttempted = true;
                writeFirst(target.First);
                secondAttempted = true;
                writeSecond(target.Second);
            }
            catch (Exception primary)
            {
                var failures = new List<Exception> { primary };
                if (secondAttempted)
                {
                    try { writeSecond(current.Second); }
                    catch (Exception rollback) { failures.Add(rollback); }
                }
                if (firstAttempted)
                {
                    try { writeFirst(current.First); }
                    catch (Exception rollback) { failures.Add(rollback); }
                }

                if (failures.Count > 1)
                    throw new FloatPairRollbackException(failures);
                throw;
            }
        }
    }

    internal static class LazyDebugMessage
    {
        internal static string? Create(bool enabled, Func<string> messageFactory)
        {
            if (messageFactory == null) throw new ArgumentNullException(nameof(messageFactory));
            return enabled ? messageFactory() : null;
        }
    }

    internal static class NoThrowAction
    {
        internal static void Invoke(Action? action)
        {
            try
            {
                action?.Invoke();
            }
            catch
            {
                // Diagnostics and callback-failure reporting must never escape into the game.
            }
        }
    }
}
