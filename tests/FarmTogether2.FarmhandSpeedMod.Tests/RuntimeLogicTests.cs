using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace FarmTogether2.FarmhandSpeedMod;

public sealed class RvaParserTests
{
    [Theory]
    [InlineData("0", 0u)]
    [InlineData("4294967295", uint.MaxValue)]
    [InlineData("0xFFFFFFFF", uint.MaxValue)]
    public void ParsesUnsignedDecimalAndHex(string text, uint expected)
    {
        Assert.True(RvaParser.TryParse(text, out uint actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("0x-1")]
    [InlineData("4294967296")]
    [InlineData("0x100000000")]
    [InlineData("")]
    public void RejectsSignedEmptyAndOverflowingValues(string text)
    {
        Assert.False(RvaParser.TryParse(text, out _));
    }

    [Fact]
    public void FourByteRangeUsesHalfOpenModuleBoundsWithoutOverflow()
    {
        Assert.True(NativeAddressRange.Contains(16u, 12u, 4u));
        Assert.False(NativeAddressRange.Contains(16u, 13u, 4u));
        Assert.False(NativeAddressRange.Contains(uint.MaxValue, uint.MaxValue - 2u, 4u));
    }
}

public sealed class ProtectedMemoryWriterTests
{
    [Fact]
    public void ProtectionRestoreFailureRollsBackBytesAndRetriesOriginalProtection()
    {
        var memory = new FakeProtectedMemory(BitConverter.GetBytes(1f))
        {
            RestoreFailuresRemaining = 1,
        };

        ProtectedWriteResult result =
            ProtectedMemoryWriter.Write(memory, 0u, BitConverter.GetBytes(2f));

        Assert.False(result.Success);
        Assert.True(result.HasOriginalProtection);
        Assert.Equal(FakeProtectedMemory.ReadOnlyProtection, result.OriginalProtection);
        Assert.True(result.BytesRestoredAfterFailure);
        Assert.True(result.ProtectionRestored);
        Assert.Equal(BitConverter.GetBytes(1f), memory.Bytes);
        Assert.Equal(FakeProtectedMemory.ReadOnlyProtection, memory.Protection);
        Assert.Equal(2, memory.RestoreCalls);
        Assert.Equal(2, memory.MakeWritableCalls);
    }

    [Fact]
    public void PersistentProtectionRestoreFailureRemainsExplicitlyRetryable()
    {
        var memory = new FakeProtectedMemory(BitConverter.GetBytes(1f))
        {
            RestoreFailuresRemaining = int.MaxValue,
        };

        ProtectedWriteResult result =
            ProtectedMemoryWriter.Write(memory, 0u, BitConverter.GetBytes(2f));

        Assert.False(result.Success);
        Assert.True(result.BytesRestoredAfterFailure);
        Assert.False(result.ProtectionRestored);
        Assert.Equal(FakeProtectedMemory.WritableProtection, memory.Protection);

        memory.RestoreFailuresRemaining = 0;
        ProtectionRestoreResult retry = ProtectedMemoryWriter.RestoreProtection(
            memory,
            0u,
            sizeof(float),
            result.OriginalProtection);

        Assert.True(retry.Success, retry.Message);
        Assert.Equal(FakeProtectedMemory.ReadOnlyProtection, memory.Protection);
    }

    [Fact]
    public void CopyFailureStillRestoresBytesAndProtection()
    {
        var memory = new FakeProtectedMemory(BitConverter.GetBytes(1f))
        {
            CopyFailuresRemaining = 1,
        };

        ProtectedWriteResult result =
            ProtectedMemoryWriter.Write(memory, 0u, BitConverter.GetBytes(2f));

        Assert.False(result.Success);
        Assert.True(result.BytesRestoredAfterFailure);
        Assert.True(result.ProtectionRestored);
        Assert.Equal(BitConverter.GetBytes(1f), memory.Bytes);
        Assert.Equal(FakeProtectedMemory.ReadOnlyProtection, memory.Protection);
    }

    private sealed class FakeProtectedMemory : IProtectedMemoryAccess
    {
        internal const uint ReadOnlyProtection = 0x20;
        internal const uint WritableProtection = 0x40;

        internal FakeProtectedMemory(byte[] bytes)
        {
            Bytes = (byte[])bytes.Clone();
        }

        internal byte[] Bytes { get; private set; }
        internal uint Protection { get; private set; } = ReadOnlyProtection;
        internal int RestoreFailuresRemaining { get; set; }
        internal int CopyFailuresRemaining { get; set; }
        internal int RestoreCalls { get; private set; }
        internal int MakeWritableCalls { get; private set; }

        public bool IsRangeValid(uint rva, uint byteCount) =>
            NativeAddressRange.Contains((uint)Bytes.Length, rva, byteCount);

        public byte[] ReadBytes(uint rva, int byteCount) =>
            Bytes.Skip(checked((int)rva)).Take(byteCount).ToArray();

        public uint MakeWritable(uint rva, uint byteCount)
        {
            MakeWritableCalls++;
            uint previous = Protection;
            Protection = WritableProtection;
            return previous;
        }

        public void CopyBytes(uint rva, byte[] bytes)
        {
            if (CopyFailuresRemaining > 0)
            {
                CopyFailuresRemaining--;
                throw new InvalidOperationException("injected copy failure");
            }

            Array.Copy(bytes, 0, Bytes, checked((int)rva), bytes.Length);
        }

        public void RestoreProtection(uint rva, uint byteCount, uint protection)
        {
            RestoreCalls++;
            if (RestoreFailuresRemaining > 0)
            {
                RestoreFailuresRemaining--;
                throw new InvalidOperationException("injected protection failure");
            }

            Protection = protection;
        }
    }
}

public sealed class NativeFloatPatchSetTests
{
    private static readonly NativeFloatPatchTarget Idle = new(4u, 1f, "idle");
    private static readonly NativeFloatPatchTarget AfterWork = new(8u, 0.1f, "after-work");
    private static readonly NativeFloatPatchTarget Teleport = new(12u, 15f, "teleport");

    [Fact]
    public void BoundsForAllTargetsAreCheckedBeforeAnyMarshalEquivalentRead()
    {
        var memory = new FakeNativeFloatMemory(15u, (4u, 1f), (8u, 0.1f), (12u, 15f));
        var patches = NewPatchSet(memory);

        NativeFloatPatchResult result = patches.Reconcile(true, 0.05f, 0f, 3f);

        Assert.False(result.Success);
        Assert.False(result.Active);
        Assert.Equal(new[] { "bounds:4:4", "bounds:8:4", "bounds:12:4" }, memory.Operations);
    }

    [Fact]
    public void DisableRestoresExactOriginalBytesAndReenableWritesSafely()
    {
        byte[] negativeZero = { 0, 0, 0, 128 };
        var memory = new FakeNativeFloatMemory(16u, (4u, 1f), (8u, 0.1f), (12u, 15f));
        memory.SetBytes(8u, negativeZero);
        var targets = new[]
        {
            Idle,
            new NativeFloatPatchTarget(8u, 0f, "after-work"),
            Teleport,
        };
        var patches = new NativeFloatPatchSet(memory, targets);

        Assert.True(patches.Reconcile(true, 0.05f, 0.02f, 3f).Success);
        NativeFloatPatchResult disabled = patches.Reconcile(false);

        Assert.True(disabled.Success, disabled.Message);
        Assert.False(disabled.Active);
        Assert.Equal(negativeZero, memory.BytesAt(8u));

        NativeFloatPatchResult reenabled = patches.Reconcile(true, 0.04f, 0.01f, 2f);
        Assert.True(reenabled.Success, reenabled.Message);
        Assert.True(reenabled.Active);
        Assert.Equal(0.04f, memory.ValueAt(4u));
        Assert.Equal(0.01f, memory.ValueAt(8u));
        Assert.Equal(2f, memory.ValueAt(12u));
    }

    [Fact]
    public void SecondWriteFailureRollsEveryTargetBackAndFailsClosed()
    {
        var memory = new FakeNativeFloatMemory(16u, (4u, 1f), (8u, 0.1f), (12u, 15f))
        {
            FailAfterMutationOnceAt = 8u,
        };
        var patches = NewPatchSet(memory);

        NativeFloatPatchResult result = patches.Reconcile(true, 0.05f, 0f, 3f);

        Assert.False(result.Success);
        Assert.False(result.Active);
        Assert.Equal(1f, memory.ValueAt(4u));
        Assert.Equal(0.1f, memory.ValueAt(8u));
        Assert.Equal(15f, memory.ValueAt(12u));
    }

    [Fact]
    public void TransientByteRestoreFailureRetainsOwnershipUntilRetrySucceeds()
    {
        var memory = new FakeNativeFloatMemory(16u, (4u, 1f), (8u, 0.1f), (12u, 15f));
        var patches = NewPatchSet(memory);
        Assert.True(patches.Reconcile(true, 0.05f, 0f, 3f).Success);
        memory.FailBeforeMutationOnceAt = 8u;

        NativeFloatPatchResult result = patches.Reconcile(false);

        Assert.False(result.Success);
        Assert.True(result.Active);
        Assert.Equal(1f, memory.ValueAt(4u));
        Assert.Equal(0f, memory.ValueAt(8u));
        Assert.Equal(15f, memory.ValueAt(12u));

        NativeFloatPatchResult retry = patches.Reconcile(false);
        Assert.True(retry.Success, retry.Message);
        Assert.False(retry.Active);
        Assert.Equal(0.1f, memory.ValueAt(8u));
    }

    [Fact]
    public void PersistentProtectionFailureKeepsPatchStateActiveAndRetryable()
    {
        var memory = new FakeNativeFloatMemory(16u, (4u, 1f), (8u, 0.1f), (12u, 15f))
        {
            PersistentProtectionFailureAt = 8u,
        };
        var patches = NewPatchSet(memory);

        NativeFloatPatchResult apply = patches.Reconcile(true, 0.05f, 0f, 3f);

        Assert.False(apply.Success);
        Assert.True(apply.Active);
        Assert.True(apply.Uncertain);
        Assert.Equal(0.1f, memory.ValueAt(8u));

        NativeFloatPatchResult firstCleanup = patches.Reconcile(false);
        Assert.False(firstCleanup.Success);
        Assert.True(firstCleanup.Active);
        Assert.True(firstCleanup.Uncertain);

        memory.PersistentProtectionFailureAt = null;
        NativeFloatPatchResult retry = patches.Reconcile(false);
        Assert.True(retry.Success, retry.Message);
        Assert.False(retry.Active);
        Assert.False(retry.Uncertain);
    }

    [Fact]
    public void PendingProtectionSurvivesPreProtectFailureAndExternalByteDrift()
    {
        var memory = new FakeNativeFloatMemory(16u, (4u, 1f), (8u, 0.1f), (12u, 15f))
        {
            CatastrophicWriteThenPreProtectFailureAt = 8u,
            ProtectionRetryFailuresRemaining = 1,
        };
        var patches = NewPatchSet(memory);

        NativeFloatPatchResult failedApply = patches.Reconcile(true, 0.05f, 0f, 3f);

        Assert.False(failedApply.Success);
        Assert.True(failedApply.Active);
        Assert.True(failedApply.Uncertain);
        Assert.True(memory.ProtectionWritable);
        Assert.Equal(1, memory.ProtectionRestoreCalls);

        memory.SetBytes(8u, BitConverter.GetBytes(7.25f));
        NativeFloatPatchResult cleanup = patches.Reconcile(false);

        Assert.True(cleanup.Success, cleanup.Message);
        Assert.False(cleanup.Active);
        Assert.False(cleanup.Uncertain);
        Assert.True(cleanup.HadExternalDrift);
        Assert.False(memory.ProtectionWritable);
        Assert.Equal(2, memory.ProtectionRestoreCalls);
        Assert.Equal(7.25f, memory.ValueAt(8u));
    }

    [Fact]
    public void RestorePreservesExternalDriftAndOnlyRevertsOwnedBytes()
    {
        var memory = new FakeNativeFloatMemory(16u, (4u, 1f), (8u, 0.1f), (12u, 15f));
        var patches = NewPatchSet(memory);
        Assert.True(patches.Reconcile(true, 0.05f, 0f, 3f).Success);
        memory.SetBytes(8u, BitConverter.GetBytes(7.25f));

        NativeFloatPatchResult result = patches.Reconcile(false);

        Assert.True(result.Success, result.Message);
        Assert.False(result.Active);
        Assert.False(result.Uncertain);
        Assert.True(result.HadExternalDrift);
        Assert.Equal(1f, memory.ValueAt(4u));
        Assert.Equal(7.25f, memory.ValueAt(8u));
        Assert.Equal(15f, memory.ValueAt(12u));
    }

    [Fact]
    public void UnexpectedOriginalValuePreventsEveryWrite()
    {
        var memory = new FakeNativeFloatMemory(16u, (4u, 9f), (8u, 0.1f), (12u, 15f));
        var patches = NewPatchSet(memory);

        NativeFloatPatchResult result = patches.Reconcile(true, 0.05f, 0f, 3f);

        Assert.False(result.Success);
        Assert.DoesNotContain(memory.Operations, value => value.StartsWith("write:", StringComparison.Ordinal));
    }

    private static NativeFloatPatchSet NewPatchSet(FakeNativeFloatMemory memory) =>
        new(memory, Idle, AfterWork, Teleport);

    private sealed class FakeNativeFloatMemory : INativeFloatMemory
    {
        private readonly uint _moduleSize;
        private readonly Dictionary<uint, byte[]> _values = new();

        internal FakeNativeFloatMemory(uint moduleSize, params (uint Rva, float Value)[] values)
        {
            _moduleSize = moduleSize;
            foreach ((uint rva, float value) in values)
                _values[rva] = BitConverter.GetBytes(value);
        }

        internal List<string> Operations { get; } = new();
        internal uint? FailBeforeMutationOnceAt { get; set; }
        internal uint? FailAfterMutationOnceAt { get; set; }
        internal uint? PersistentProtectionFailureAt { get; set; }
        internal uint? CatastrophicWriteThenPreProtectFailureAt { get; set; }
        internal int ProtectionRetryFailuresRemaining { get; set; }
        internal int ProtectionRestoreCalls { get; private set; }
        internal bool ProtectionWritable { get; private set; }
        private int CatastrophicWriteStage { get; set; }

        public bool IsRangeValid(uint rva, uint byteCount)
        {
            Operations.Add($"bounds:{rva}:{byteCount}");
            return NativeAddressRange.Contains(_moduleSize, rva, byteCount);
        }

        public byte[] ReadBytes(uint rva, int byteCount)
        {
            Operations.Add($"read:{rva}:{byteCount}");
            return (byte[])_values[rva].Clone();
        }

        public ProtectedWriteResult WriteBytes(
            uint rva,
            byte[] bytes,
            uint? originalProtectionToRestore)
        {
            uint originalProtection = originalProtectionToRestore ?? 0x20u;
            if (CatastrophicWriteThenPreProtectFailureAt == rva)
            {
                CatastrophicWriteStage++;
                if (CatastrophicWriteStage == 1)
                {
                    _values[rva] = (byte[])bytes.Clone();
                    ProtectionWritable = true;
                    Operations.Add($"write:{rva}:rollback-and-protection-pending");
                    return new ProtectedWriteResult(
                        false,
                        true,
                        originalProtection,
                        false,
                        false,
                        "injected byte rollback and protection restore failure");
                }

                CatastrophicWriteThenPreProtectFailureAt = null;
                Operations.Add($"write:{rva}:failed-before-protection");
                return new ProtectedWriteResult(
                    false,
                    false,
                    0u,
                    false,
                    false,
                    "injected MakeWritable failure before protection capture");
            }

            if (FailBeforeMutationOnceAt == rva)
            {
                FailBeforeMutationOnceAt = null;
                Operations.Add($"write:{rva}:failed-before");
                return new ProtectedWriteResult(
                    false,
                    true,
                    originalProtection,
                    true,
                    true,
                    "injected write failure before mutation");
            }

            byte[] original = (byte[])_values[rva].Clone();
            _values[rva] = (byte[])bytes.Clone();
            if (FailAfterMutationOnceAt == rva)
            {
                FailAfterMutationOnceAt = null;
                _values[rva] = original;
                Operations.Add($"write:{rva}:failed-after");
                return new ProtectedWriteResult(
                    false,
                    true,
                    originalProtection,
                    true,
                    true,
                    "injected post-write failure");
            }

            if (PersistentProtectionFailureAt == rva)
            {
                _values[rva] = original;
                Operations.Add($"write:{rva}:protection-pending");
                return new ProtectedWriteResult(
                    false,
                    true,
                    originalProtection,
                    true,
                    false,
                    "injected persistent protection failure");
            }

            Operations.Add($"write:{rva}");
            return new ProtectedWriteResult(
                true,
                true,
                originalProtection,
                false,
                true,
                "ok");
        }

        public ProtectionRestoreResult RetryRestoreProtection(
            uint rva,
            uint byteCount,
            uint originalProtection)
        {
            ProtectionRestoreCalls++;
            Operations.Add($"restore-protection:{rva}:{originalProtection}");
            if (PersistentProtectionFailureAt == rva)
                return new ProtectionRestoreResult(false, "injected persistent protection failure");
            if (ProtectionRetryFailuresRemaining > 0)
            {
                ProtectionRetryFailuresRemaining--;
                return new ProtectionRestoreResult(false, "injected transient protection failure");
            }

            ProtectionWritable = false;
            return new ProtectionRestoreResult(true, "ok");
        }

        internal byte[] BytesAt(uint rva) => (byte[])_values[rva].Clone();
        internal float ValueAt(uint rva) => BitConverter.ToSingle(_values[rva], 0);
        internal void SetBytes(uint rva, byte[] bytes) => _values[rva] = (byte[])bytes.Clone();
    }
}

public sealed class ManagedPatchLifecycleTests
{
    [Fact]
    public void GateActivatesOnlyAfterCleanupApplyOwnerVerificationAndSharedOwnerWrite()
    {
        var events = new List<string>();
        var ownedTargets = new HashSet<string>(StringComparer.Ordinal);
        var lifecycle = new ManagedPatchLifecycle();

        ManagedPatchResult result = lifecycle.Activate(
            new[] { "one", "two" },
            target =>
            {
                events.Add($"patch:{target}");
                ownedTargets.Add(target);
            },
            () =>
            {
                events.Add("unpatch");
                ownedTargets.Clear();
            },
            target =>
            {
                events.Add($"verify:{target}:{ownedTargets.Contains(target)}");
                return ownedTargets.Contains(target);
            },
            active => events.Add($"gate:{active}"),
            want => events.Add($"owner:{want}"),
            wantsOwner: true);

        Assert.True(result.Success, result.Message);
        Assert.True(lifecycle.IsReady);
        Assert.Equal(
            new[]
            {
                "gate:False",
                "owner:False",
                "unpatch",
                "verify:one:False",
                "verify:two:False",
                "patch:one",
                "patch:two",
                "verify:one:True",
                "verify:two:True",
                "owner:True",
                "gate:True",
            },
            events);
    }

    [Fact]
    public void ResidualOwnerAfterInitialCleanupPreventsEveryPatch()
    {
        var events = new List<string>();
        var ownedTargets = new HashSet<string>(StringComparer.Ordinal) { "two" };
        var lifecycle = new ManagedPatchLifecycle();

        ManagedPatchResult result = lifecycle.Activate(
            new[] { "one", "two" },
            target => events.Add($"patch:{target}"),
            () => events.Add("unpatch-with-residual"),
            ownedTargets.Contains,
            active => events.Add($"gate:{active}"),
            want => events.Add($"owner:{want}"),
            wantsOwner: true);

        Assert.False(result.Success);
        Assert.False(lifecycle.IsReady);
        Assert.DoesNotContain(events, value => value.StartsWith("patch:", StringComparison.Ordinal));
        Assert.Contains("unpatch-with-residual", events);
        Assert.DoesNotContain("gate:True", events);
    }

    [Fact]
    public void MissingOwnerAfterApplyTriggersRollbackAndVerifiesNoResidualOwners()
    {
        var events = new List<string>();
        var ownedTargets = new HashSet<string>(StringComparer.Ordinal);
        var lifecycle = new ManagedPatchLifecycle();

        ManagedPatchResult result = lifecycle.Activate(
            new[] { "one", "two" },
            target =>
            {
                events.Add($"patch:{target}");
                if (target == "one") ownedTargets.Add(target);
            },
            () =>
            {
                events.Add("unpatch");
                ownedTargets.Clear();
            },
            ownedTargets.Contains,
            active => events.Add($"gate:{active}"),
            want => events.Add($"owner:{want}"),
            wantsOwner: true);

        Assert.False(result.Success);
        Assert.False(lifecycle.IsReady);
        Assert.Equal(2, events.Count(value => value == "unpatch"));
        Assert.DoesNotContain("gate:True", events);
        Assert.Empty(ownedTargets);
        Assert.Equal("owner:False", events[^1]);
    }

    [Fact]
    public void DeactivateVerifiesThatUnloadRemovedEveryOwner()
    {
        var ownedTargets = new HashSet<string>(StringComparer.Ordinal) { "one", "two" };
        var lifecycle = new ManagedPatchLifecycle();

        ManagedPatchResult result = lifecycle.Deactivate(
            new[] { "one", "two" },
            ownedTargets.Clear,
            ownedTargets.Contains,
            RuntimePatchGate.SetActive,
            _ => { });

        Assert.True(result.Success, result.Message);
        Assert.False(RuntimePatchGate.IsActive);
        Assert.Empty(ownedTargets);
    }
}

public sealed class SharedOwnerTransactionTests
{
    [Fact]
    public void SetterFailureRollsBackNewMembershipAndSharedValue()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool sharedValue = false;
        int calls = 0;

        bool result = SharedOwnerTransaction.TrySetOwner(
            owners,
            "farmhand",
            true,
            value =>
            {
                sharedValue = value;
                if (++calls == 1) throw new InvalidOperationException("injected setter failure");
            },
            out bool sharedWant,
            out _);

        Assert.False(result);
        Assert.False(sharedWant);
        Assert.False(sharedValue);
        Assert.Empty(owners);
    }

    [Fact]
    public void SetterFailureRestoresRemovedMembership()
    {
        var owners = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["farmhand"] = true,
        };
        bool sharedValue = true;
        int calls = 0;

        bool result = SharedOwnerTransaction.TrySetOwner(
            owners,
            "farmhand",
            false,
            value =>
            {
                sharedValue = value;
                if (++calls == 1) throw new InvalidOperationException("injected setter failure");
            },
            out bool sharedWant,
            out _);

        Assert.False(result);
        Assert.True(sharedWant);
        Assert.True(sharedValue);
        Assert.True(owners.ContainsKey("farmhand"));
    }
}

public sealed class SingleInstanceGuardTests
{
    [Fact]
    public void DuplicateInstancesCannotReplaceOrReleaseTheActiveOwner()
    {
        var guard = new SingleInstanceGuard<object>();
        var first = new object();
        var second = new object();

        Assert.Equal(SingleInstanceAcquireResult.Acquired, guard.TryAcquire(first));
        Assert.Equal(SingleInstanceAcquireResult.AlreadyOwnedByCaller, guard.TryAcquire(first));
        Assert.Equal(SingleInstanceAcquireResult.AnotherInstanceActive, guard.TryAcquire(second));
        Assert.Same(first, guard.Current);
        Assert.False(guard.Release(second));
        Assert.Same(first, guard.Current);
        Assert.True(guard.Release(first));
        Assert.Null(guard.Current);
        Assert.Equal(SingleInstanceAcquireResult.Acquired, guard.TryAcquire(second));
    }
}

public sealed class OwnedComponentRegistrationTests
{
    [Fact]
    public void ComponentWithoutCreationPermitIsRejected()
    {
        var registration = new OwnedComponentRegistration<object, object>();
        var owner = new object();
        var component = new object();

        Assert.Equal(
            OwnedComponentRegistrationResult.RejectedNoCreationPending,
            registration.TryRegister(owner, component));
        Assert.Null(registration.Current);
    }

    [Fact]
    public void OnlyTheOwnerHoldingTheCreationPermitCanRegisterAndComplete()
    {
        var registration = new OwnedComponentRegistration<object, object>();
        var owner = new object();
        var otherOwner = new object();
        var component = new object();

        Assert.True(registration.BeginCreation(owner));
        Assert.Equal(
            OwnedComponentRegistrationResult.RejectedWrongOwner,
            registration.TryRegister(otherOwner, component));
        Assert.Equal(
            OwnedComponentRegistrationResult.Registered,
            registration.TryRegister(owner, component));
        Assert.Equal(
            OwnedComponentCompletionResult.RejectedWrongOwner,
            registration.CompleteCreation(otherOwner, component));
        Assert.Equal(
            OwnedComponentCompletionResult.Completed,
            registration.CompleteCreation(owner, component));
        Assert.Same(component, registration.Current);
    }

    [Fact]
    public void CompletionRequiresTheExactAwakeRegisteredInstance()
    {
        var registration = new OwnedComponentRegistration<object, object>();
        var owner = new object();
        var registeredComponent = new object();
        var returnedComponent = new object();

        Assert.True(registration.BeginCreation(owner));
        Assert.Equal(
            OwnedComponentRegistrationResult.Registered,
            registration.TryRegister(owner, registeredComponent));
        Assert.Equal(
            OwnedComponentRegistrationResult.RejectedDifferentComponent,
            registration.TryRegister(owner, returnedComponent));
        Assert.Equal(
            OwnedComponentCompletionResult.ReturnedDifferentComponent,
            registration.CompleteCreation(owner, returnedComponent));
        Assert.Same(registeredComponent, registration.Current);
        Assert.False(registration.TryClear(owner, returnedComponent));
        Assert.True(registration.TryClear(owner, registeredComponent));
        Assert.Null(registration.Current);
    }

    [Fact]
    public void CompletionAcceptsAnEquivalentNativeWrapperOnlyThroughTheExplicitComparator()
    {
        var registration = new OwnedComponentRegistration<object, FakeNativeComponent>();
        var owner = new object();
        var registeredComponent = new FakeNativeComponent(new IntPtr(0x1234));
        var returnedWrapper = new FakeNativeComponent(new IntPtr(0x1234));

        Assert.True(registration.BeginCreation(owner));
        Assert.Equal(
            OwnedComponentRegistrationResult.Registered,
            registration.TryRegister(owner, registeredComponent));
        Assert.Equal(
            OwnedComponentCompletionResult.Completed,
            registration.CompleteCreation(
                owner,
                returnedWrapper,
                static (registered, returned) =>
                    registered.Pointer != IntPtr.Zero &&
                    registered.Pointer == returned.Pointer));
        Assert.Same(registeredComponent, registration.Current);
        Assert.True(registration.TryClear(owner, registeredComponent));
    }

    [Fact]
    public void CastFailureCancellationRetainsTheAwakeRegisteredInstanceForCleanup()
    {
        var registration = new OwnedComponentRegistration<object, object>();
        var owner = new object();
        var component = new object();

        Assert.True(registration.BeginCreation(owner));
        Assert.Equal(
            OwnedComponentRegistrationResult.Registered,
            registration.TryRegister(owner, component));
        Assert.True(registration.CancelCreation(owner));
        Assert.Same(component, registration.Current);
        Assert.False(registration.BeginCreation(owner));
        Assert.True(registration.TryClear(owner, component));
        Assert.True(registration.BeginCreation(owner));
    }

    [Fact]
    public void CompletionWithoutAwakeRegistrationFailsClosed()
    {
        var registration = new OwnedComponentRegistration<object, object>();
        var owner = new object();
        var returnedComponent = new object();

        Assert.True(registration.BeginCreation(owner));
        Assert.Equal(
            OwnedComponentCompletionResult.MissingRegistration,
            registration.CompleteCreation(owner, returnedComponent));
        Assert.Null(registration.Current);
        Assert.False(registration.CancelCreation(owner));
    }

    private sealed class FakeNativeComponent
    {
        internal FakeNativeComponent(IntPtr pointer)
        {
            Pointer = pointer;
        }

        internal IntPtr Pointer { get; }
    }
}

public sealed class CleanupTransactionTests
{
    [Fact]
    public void EveryCleanupStepRunsAndFailuresAreAggregated()
    {
        var events = new List<string>();

        CleanupTransactionResult result = CleanupTransaction.Run(
            new CleanupStep("first", () =>
            {
                events.Add("first");
                return CleanupStepResult.Failed("injected result failure");
            }),
            new CleanupStep("second", () =>
            {
                events.Add("second");
                throw new InvalidOperationException("injected exception");
            }),
            new CleanupStep("third", () =>
            {
                events.Add("third");
                return CleanupStepResult.Completed("ok");
            }));

        Assert.False(result.Success);
        Assert.Equal(new[] { "first", "second", "third" }, events);
        Assert.Equal(2, result.Failures.Count);
        Assert.Contains("first: injected result failure", result.Failures);
        Assert.Contains(result.Failures, value => value.Contains("second: InvalidOperationException", StringComparison.Ordinal));
    }
}

public sealed class RuntimeFailureLatchTests
{
    [Fact]
    public void FirstFailureRemainsUntilSuccessfulCleanupClearsIt()
    {
        var latch = new RuntimeFailureLatch();

        latch.Mark("first failure");
        latch.Mark("later failure");

        Assert.True(latch.NeedsCleanup);
        Assert.Equal("first failure", latch.Reason);
        latch.Clear();
        Assert.False(latch.NeedsCleanup);
    }
}

public sealed class RuntimePolicyTests
{
    [Fact]
    public void OwnerAndNativePatchFollowMasterRespectAndIdleSwitches()
    {
        Assert.True(FarmhandRuntimePolicy.ShouldOwnThrottle(true, true, false, true));
        Assert.False(FarmhandRuntimePolicy.ShouldOwnThrottle(false, true, false, true));
        Assert.False(FarmhandRuntimePolicy.ShouldOwnThrottle(true, true, true, true));
        Assert.False(FarmhandRuntimePolicy.ShouldOwnThrottle(true, true, false, false));

        Assert.True(FarmhandRuntimePolicy.ShouldApplyNativeIdlePatch(true, true, false, true));
        Assert.False(FarmhandRuntimePolicy.ShouldApplyNativeIdlePatch(false, true, false, true));
        Assert.False(FarmhandRuntimePolicy.ShouldApplyNativeIdlePatch(true, false, false, true));
        Assert.False(FarmhandRuntimePolicy.ShouldApplyNativeIdlePatch(true, true, true, true));
        Assert.False(FarmhandRuntimePolicy.ShouldApplyNativeIdlePatch(true, true, false, false));
    }
}

public sealed class FractionalTickAccumulatorTests
{
    [Fact]
    public void OneHundredSingleTicksAtOnePointFiveProduceExactlyOneHundredFifty()
    {
        var accumulator = new FractionalTickAccumulator();
        ulong total = 0;

        for (int index = 0; index < 100; index++)
            total += accumulator.Scale(1u, 1.5f);

        Assert.Equal(150ul, total);
    }

    [Fact]
    public void MultiplierChangeAndExplicitConfigResetDiscardOldRemainder()
    {
        var accumulator = new FractionalTickAccumulator();
        Assert.Equal(1u, accumulator.Scale(1u, 1.5f));

        Assert.Equal(2u, accumulator.Scale(1u, 2f));
        Assert.Equal(1u, accumulator.Scale(1u, 1.5f));
        accumulator.Reset();
        Assert.Equal(1u, accumulator.Scale(1u, 1.5f));
    }

    [Fact]
    public void OverflowSaturatesAndClearsRemainder()
    {
        var accumulator = new FractionalTickAccumulator();
        Assert.Equal(uint.MaxValue, accumulator.Scale(uint.MaxValue, 1.5f));
        Assert.Equal(1u, accumulator.Scale(1u, 1.5f));
    }
}

public sealed class NativeIdentityFractionalTickAccumulatorTests
{
    [Fact]
    public void TwoWorkersInterleavedAtOnePointFiveKeepIndependentRemainders()
    {
        var accumulators = new NativeIdentityFractionalTickAccumulators();
        var first = new IntPtr(0x1234);
        var second = new IntPtr(0x5678);

        Assert.Equal(1u, accumulators.Scale(first, 11u, 1u, 1.5f));
        Assert.Equal(1u, accumulators.Scale(second, 22u, 1u, 1.5f));
        Assert.Equal(2u, accumulators.Scale(first, 11u, 1u, 1.5f));
        Assert.Equal(2u, accumulators.Scale(second, 22u, 1u, 1.5f));
    }

    [Fact]
    public void WrapperRecreationForTheSameNativeIdentityPreservesRemainder()
    {
        var accumulators = new NativeIdentityFractionalTickAccumulators();
        var pointerReadFromFirstWrapper = new IntPtr(0x1234);
        var pointerReadFromRecreatedWrapper = new IntPtr(0x1234);

        Assert.Equal(1u, accumulators.Scale(pointerReadFromFirstWrapper, 11u, 1u, 1.5f));
        Assert.Equal(2u, accumulators.Scale(pointerReadFromRecreatedWrapper, 11u, 1u, 1.5f));
    }

    [Fact]
    public void PointerReuseWithANewBuildingIdStartsANewGeneration()
    {
        var accumulators = new NativeIdentityFractionalTickAccumulators();
        var reusedPointer = new IntPtr(0x1234);

        Assert.Equal(1u, accumulators.Scale(reusedPointer, 11u, 1u, 1.5f));
        Assert.Equal(1u, accumulators.Scale(reusedPointer, 12u, 1u, 1.5f));
        Assert.Equal(2u, accumulators.Scale(reusedPointer, 12u, 1u, 1.5f));
    }

    [Fact]
    public void RemovalOnlyClearsTheMatchingGenerationAndResetClearsTheFarm()
    {
        var accumulators = new NativeIdentityFractionalTickAccumulators();
        var pointer = new IntPtr(0x1234);

        Assert.Equal(1u, accumulators.Scale(pointer, 11u, 1u, 1.5f));
        Assert.False(accumulators.Remove(pointer, 12u));
        Assert.Equal(2u, accumulators.Scale(pointer, 11u, 1u, 1.5f));
        Assert.True(accumulators.Remove(pointer, 11u));
        Assert.Equal(1u, accumulators.Scale(pointer, 11u, 1u, 1.5f));

        accumulators.Reset();
        Assert.Equal(1u, accumulators.Scale(pointer, 11u, 1u, 1.5f));
    }
}

public sealed class WorkDurationScalingTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void MissingEitherMemberLeavesBothDurationsUntouched(bool workResolved, bool animationResolved)
    {
        var current = new FloatPair(2f, 3f);

        bool scaled = WorkDurationScaling.TryScale(
            workResolved,
            animationResolved,
            current,
            multiplier: 2f,
            minimum: 0.02f,
            out FloatPair result);

        Assert.False(scaled);
        Assert.Equal(current.First, result.First);
        Assert.Equal(current.Second, result.Second);
    }

    [Fact]
    public void BothMembersScaleTogether()
    {
        Assert.True(WorkDurationScaling.TryScale(
            true,
            true,
            new FloatPair(2f, 3f),
            2f,
            0.02f,
            out FloatPair result));

        Assert.Equal(1f, result.First);
        Assert.Equal(1.5f, result.Second);
    }

    [Fact]
    public void SecondMemberWriteFailureRollsBackTheFirstMember()
    {
        float work = 2f;
        float animation = 3f;
        int animationWrites = 0;

        Assert.Throws<InvalidOperationException>(() => FloatPairTransaction.Write(
            new FloatPair(work, animation),
            new FloatPair(1f, 1.5f),
            value => work = value,
            value =>
            {
                animationWrites++;
                if (animationWrites == 1)
                    throw new InvalidOperationException("injected animation write failure");
                animation = value;
            }));

        Assert.Equal(2f, work);
        Assert.Equal(3f, animation);
    }

    [Fact]
    public void RollbackFailureIsReportedAsFailClosedCondition()
    {
        float work = 2f;
        float animation = 3f;
        int workWrites = 0;
        int animationWrites = 0;

        FloatPairRollbackException error = Assert.Throws<FloatPairRollbackException>(() =>
            FloatPairTransaction.Write(
                new FloatPair(work, animation),
                new FloatPair(1f, 1.5f),
                value =>
                {
                    workWrites++;
                    if (workWrites == 2)
                        throw new InvalidOperationException("injected work rollback failure");
                    work = value;
                },
                value =>
                {
                    animationWrites++;
                    if (animationWrites == 1)
                        throw new InvalidOperationException("injected animation write failure");
                    animation = value;
                }));

        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.Equal(1f, work);
        Assert.Equal(3f, animation);
    }
}

public sealed class WorkDurationOwnershipTrackerTests
{
    [Fact]
    public void UnchangedPluginOwnedPairIsNotScaledTwice()
    {
        var tracker = new WorkDurationOwnershipTracker<NativeObjectIdentity>();
        var identity = new NativeObjectIdentity(new IntPtr(0x1234), 17);
        var original = new FloatPair(0.6f, 1.2f);
        var scaled = new FloatPair(0.2f, 0.4f);

        Assert.True(tracker.ShouldScale(identity, original));
        tracker.Record(identity, scaled);
        Assert.False(tracker.ShouldScale(identity, scaled));
        Assert.False(tracker.ShouldScale(
            new NativeObjectIdentity(new IntPtr(0x1234), 17),
            scaled));
    }

    [Fact]
    public void NewOriginalPairReplacesOwnershipAndCanBeScaled()
    {
        var tracker = new WorkDurationOwnershipTracker<NativeObjectIdentity>();
        var identity = new NativeObjectIdentity(new IntPtr(0x1234), 17);
        tracker.Record(identity, new FloatPair(0.2f, 0.4f));

        Assert.True(tracker.ShouldScale(identity, new FloatPair(0.8f, 1.6f)));
        tracker.Record(identity, new FloatPair(0.4f, 0.8f));
        Assert.False(tracker.ShouldScale(identity, new FloatPair(0.4f, 0.8f)));
    }

    [Fact]
    public void PointerReuseWithANewInstanceIdIsANewView()
    {
        var tracker = new WorkDurationOwnershipTracker<NativeObjectIdentity>();
        var oldIdentity = new NativeObjectIdentity(new IntPtr(0x1234), 17);
        var newIdentity = new NativeObjectIdentity(new IntPtr(0x1234), 18);
        var scaled = new FloatPair(0.2f, 0.4f);
        tracker.Record(oldIdentity, scaled);

        Assert.True(tracker.ShouldScale(newIdentity, scaled));
    }

    [Fact]
    public void CleanupResetAllowsASurvivingViewToBeScaledAgain()
    {
        var tracker = new WorkDurationOwnershipTracker<NativeObjectIdentity>();
        var identity = new NativeObjectIdentity(new IntPtr(0x1234), 17);
        var scaled = new FloatPair(0.2f, 0.4f);
        tracker.Record(identity, scaled);
        Assert.False(tracker.ShouldScale(identity, scaled));

        tracker.Reset();

        Assert.True(tracker.ShouldScale(identity, scaled));
    }
}

public sealed class LazyDebugMessageTests
{
    [Fact]
    public void DisabledLoggingDoesNotEvaluateInterpolatedMessageFactory()
    {
        bool evaluated = false;

        string? message = LazyDebugMessage.Create(false, () =>
        {
            evaluated = true;
            return $"expensive {DateTime.UtcNow:O}";
        });

        Assert.Null(message);
        Assert.False(evaluated);
    }
}

public sealed class NoThrowActionTests
{
    [Fact]
    public void SuccessfulActionStillRuns()
    {
        bool invoked = false;

        NoThrowAction.Invoke(() => invoked = true);

        Assert.True(invoked);
    }

    [Fact]
    public void DiagnosticFailureNeverEscapes()
    {
        Exception? escaped = Record.Exception(() =>
            NoThrowAction.Invoke(() => throw new InvalidOperationException("injected diagnostic failure")));

        Assert.Null(escaped);
    }
}
