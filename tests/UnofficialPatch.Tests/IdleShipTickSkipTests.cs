using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Bullets;
using Cosmoteer.Bullets.Physics;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Buffs;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Ships.Statuses;
using Cosmoteer.Ships.Statuses.Subhandlers;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.MediaEffects;
using Halfling;
using Halfling.Geometry;
using Halfling.Scene2D;
using Halfling.Timing;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class IdleShipTickSkipTests
{
    private const string TestId = "morgott.unofficialpatch.tests.idleshiptickskip";

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(IdleShipTickSkip.IsRequested("0"));
        Assert.True(IdleShipTickSkip.IsRequested(null));
        Assert.True(IdleShipTickSkip.IsRequested("1"));
        Assert.Equal(IdleShipTickSkip.Requested ? 5 : 0, IdleShipTickSkip.Patches.Length);
    }

    [Fact]
    public void NativeContractsAndTargetsArePinnedAndFailClosed()
    {
        IdleShipTickSkip.ValidateNative();

        foreach ((MethodBase target, _) in IdleShipTickSkip.AllPatches)
        {
            Assert.False(SharedGenericRetarget.IsShared(target));
            Assert.Empty(Patcher.FindR2RInliners(target));
        }

        // ShipStatusManager.FixedUpdate transpiler adds the 4-instruction empty fast-path and replaces callvirt FixedUpdate.
        List<CodeInstruction> originalSsm = PatchProcessor.GetOriginalInstructions(IdleShipTickSkip.ShipStatusManagerFixedUpdateTarget);
        List<CodeInstruction> patchedSsm = IdleShipTickSkip.ShipStatusManagerFixedUpdateHook
            .Transpiler(originalSsm, new DynamicMethod("ssm", null, null).GetILGenerator()).ToList();
        Assert.Equal(originalSsm.Count + 4, patchedSsm.Count);
        Assert.Contains(patchedSsm, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(IdleShipTickSkip), Name: nameof(IdleShipTickSkip.ShouldSkipEmptyManager) });
        Assert.Contains(patchedSsm, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(IdleShipTickSkip), Name: nameof(IdleShipTickSkip.DispatchHandlerFixedUpdate) });
        Assert.DoesNotContain(patchedSsm, ci => ci.opcode == OpCodes.Callvirt && ci.operand is MethodInfo { Name: nameof(IFixedUpdateableSceneObject.FixedUpdate) });

        // Mutating any pinned target IL must throw (fail-closed to vanilla).
        AssertMutatedIlThrows(IdleShipTickSkip.ShipStatusManagerFixedUpdateTarget,
            code => _ = IdleShipTickSkip.ShipStatusManagerFixedUpdateHook.Transpiler(code, new DynamicMethod("ssm2", null, null).GetILGenerator()).ToList());
        AssertMutatedIlThrows(IdleShipTickSkip.BulletEmitterOnPartAttachedTarget,
            code => _ = IdleShipTickSkip.BulletEmitterOnPartAttachedHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(IdleShipTickSkip.BulletEmitterOnPartDetachingTarget,
            code => _ = IdleShipTickSkip.BulletEmitterOnPartDetachingHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(IdleShipTickSkip.BulletEmitterEmitTarget,
            code => _ = IdleShipTickSkip.BulletEmitterEmitHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(IdleShipTickSkip.BulletEmitterUpdateOffsetsTarget,
            code => _ = IdleShipTickSkip.BulletEmitterUpdateOffsetsHook.Transpiler(code).ToList());
    }

    [Fact]
    public void InitializeFailsClosedWhenHooksAreMissing()
    {
        IdleShipTickSkip.Disable();
        Assert.Throws<InvalidOperationException>(() => IdleShipTickSkip.InitializeInstalled(TestId + ".missing"));
        Assert.False(IdleShipTickSkip.Ready);
    }

    [Fact]
    public void ShipStatusManagerSkipsEmptyHandlersPreservesPendingMergeOrderAndIntegrityHash()
    {
        var harmony = new Harmony(TestId);
        try
        {
            PatchAll(harmony);
            Assert.True(IdleShipTickSkip.InitializeInstalled(TestId));

            ShipStatusManager manager = CreateStatusManager();
            Assert.Equal(6, manager.FixedUpdateBucket);

            // Both lists empty: returns cleanly without touching lists.
            InvokeFixedUpdate(manager);
            Assert.Empty(manager._updateableHandlers);
            Assert.Empty(manager._pendingUpdateableHandlers);

            // Pending handlers merge in exact order; empty TileStatusHandler & PartStatusHandler are skipped while custom handlers run.
            var log = new List<string>();
            var recA = new RecordingFixedUpdateable("A", log);
            var recB = new RecordingFixedUpdateable("B", log);
            TileStatusHandler emptyTile = CreateEmptyTileHandler();
            PartStatusHandler emptyPart = CreateEmptyPartHandler();
            StatusType tileType = (StatusType)RuntimeHelpers.GetUninitializedObject(typeof(StatusType));
            StatusType partType = (StatusType)RuntimeHelpers.GetUninitializedObject(typeof(StatusType));
            manager._tileHandlers.Add(tileType, emptyTile);
            manager._partHandlers.Add(partType, emptyPart);

            manager._pendingUpdateableHandlers.Add(recA);
            manager._pendingUpdateableHandlers.Add(emptyTile);
            manager._pendingUpdateableHandlers.Add(emptyPart);
            manager._pendingUpdateableHandlers.Add(recB);

            int hashBefore = ComputeIntegrityHash(manager);
            InvokeFixedUpdate(manager);
            int hashAfter = ComputeIntegrityHash(manager);

            Assert.Empty(manager._pendingUpdateableHandlers);
            Assert.Equal(new IFixedUpdateableSceneObject[] { recA, emptyTile, emptyPart, recB }, manager._updateableHandlers);
            Assert.Equal(["A", "B"], log);
            Assert.Equal(hashBefore, hashAfter);
        }
        finally
        {
            IdleShipTickSkip.Disable();
            harmony.UnpatchAll(TestId);
        }
    }

    [Fact]
    public void StatusHandlerFallbackTriggersForNonEmptyCustomShapeContinuousExpiryTickerTileTransferAndDiffuser()
    {
        var harmony = new Harmony(TestId);
        var counterHarmony = new Harmony(TestId + ".counter");
        try
        {
            PatchAll(harmony);
            Assert.True(IdleShipTickSkip.InitializeInstalled(TestId));

            // Count actual calls entering StatusHandler<T>.FixedUpdate without executing vanilla body (which requires a full SimRoot).
            counterHarmony.Patch(
                typeof(StatusHandler<IntVector2>).GetMethod("Halfling.Scene2D.IFixedUpdateableSceneObject.FixedUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!,
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CountStatusFixedUpdatePrefix)));
            counterHarmony.Patch(
                typeof(StatusHandler<Part>).GetMethod("Halfling.Scene2D.IFixedUpdateableSceneObject.FixedUpdate", BindingFlags.Instance | BindingFlags.NonPublic)!,
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CountStatusFixedUpdatePrefix)));

            TileStatusHandler tile = CreateEmptyTileHandler();
            PartStatusHandler part = CreateEmptyPartHandler();
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile));
            Assert.True(IdleShipTickSkip.CanSkipHandler(part));

            // Empty handlers skipped through patched ShipStatusManager.FixedUpdate.
            ShipStatusManager manager = CreateStatusManager();
            manager._updateableHandlers.Add(tile);
            manager._updateableHandlers.Add(part);
            _statusFixedUpdateCalls = 0;
            InvokeFixedUpdate(manager);
            Assert.Equal(0, _statusFixedUpdateCalls);

            // 1. Non-empty StatusCount falls back.
            SetStatusCount(tile, 1);
            Assert.False(IdleShipTickSkip.CanSkipHandler(tile));
            _statusFixedUpdateCalls = 0;
            InvokeFixedUpdate(manager);
            Assert.Equal(1, _statusFixedUpdateCalls);
            SetStatusCount(tile, 0);
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile));

            SetStatusCount(part, 2);
            Assert.False(IdleShipTickSkip.CanSkipHandler(part));
            SetStatusCount(part, 0);
            Assert.True(IdleShipTickSkip.CanSkipHandler(part));

            // 2. Pending custom-shape effect node falls back even when StatusCount == 0.
            var customShape = (StatusCustomShapeEffectHandler<IntVector2>)RuntimeHelpers.GetUninitializedObject(typeof(StatusCustomShapeEffectHandler<IntVector2>));
            AccessTools.Field(typeof(StatusHandler<IntVector2>), "_customShapeEffectHandler")!.SetValue(tile, customShape);
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile)); // _effectNode is still null
            AccessTools.Field(typeof(StatusCustomShapeEffectHandler<IntVector2>), "_effectNode")!
                .SetValue(customShape, RuntimeHelpers.GetUninitializedObject(typeof(MultiMediaEffectNode)));
            Assert.False(IdleShipTickSkip.CanSkipHandler(tile));
            _statusFixedUpdateCalls = 0;
            InvokeFixedUpdate(manager);
            Assert.Equal(1, _statusFixedUpdateCalls);
            AccessTools.Field(typeof(StatusCustomShapeEffectHandler<IntVector2>), "_effectNode")!.SetValue(customShape, null);
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile));

            // 3. Pending TileStatusHandler._statusesToTransfer falls back even when StatusCount == 0.
            tile._statusesToTransfer.Add(new IntVector2(1, 2), []);
            Assert.False(IdleShipTickSkip.CanSkipHandler(tile));
            _statusFixedUpdateCalls = 0;
            InvokeFixedUpdate(manager);
            Assert.Equal(1, _statusFixedUpdateCalls);
            tile._statusesToTransfer.Clear();
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile));

            // 4. Non-empty diffusion bounds with diffuser present falls back even when StatusCount == 0.
            AccessTools.Field(typeof(TileStatusHandler), "_diffuser")!
                .SetValue(tile, RuntimeHelpers.GetUninitializedObject(typeof(StatusDiffuser)));
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile)); // Bounds.Area == 0
            tile.BoundsTracker.Track(new IntRect(0, 0, 1, 1));
            Assert.False(IdleShipTickSkip.CanSkipHandler(tile));
            tile.BoundsTracker.Clear();
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile));

            // 5. Pending expiry tracker entry falls back even when StatusCount == 0.
            var expiringStatus = new Status<IntVector2>(new IntVector2(0, 0), 0f, 5f, 1f);
            tile._expiryTracker.HandleAddedStatus(expiringStatus);
            Assert.False(IdleShipTickSkip.CanSkipHandler(tile));
            tile._expiryTracker.Clear();
            Assert.True(IdleShipTickSkip.CanSkipHandler(tile));

            // 6. Pending ticker entry falls back even when StatusCount == 0.
            var ticker = new StatusTicker<Part>((StatusType)RuntimeHelpers.GetUninitializedObject(typeof(StatusType)), 1f);
            AccessTools.Field(typeof(StatusHandler<Part>), "_ticker")!.SetValue(part, ticker);
            Assert.True(IdleShipTickSkip.CanSkipHandler(part));
            ticker.AddStatus(new Status<Part>((Part)RuntimeHelpers.GetUninitializedObject(typeof(Part)), 0f, 5f, 1f));
            Assert.False(IdleShipTickSkip.CanSkipHandler(part));
            ticker.Clear();
            Assert.True(IdleShipTickSkip.CanSkipHandler(part));

            // 7. Pending continuous effect falls back even when StatusCount == 0.
            var continuous = new Dictionary<Status<Part>, MultiMediaEffectNode>
            {
                [new Status<Part>((Part)RuntimeHelpers.GetUninitializedObject(typeof(Part)), 0f, 5f, 1f)] =
                    (MultiMediaEffectNode)RuntimeHelpers.GetUninitializedObject(typeof(MultiMediaEffectNode)),
            };
            AccessTools.Field(typeof(StatusEffectApplicator<Part>), "_continuousEffects")!.SetValue(part._effectApplicator, continuous);
            Assert.False(IdleShipTickSkip.CanSkipHandler(part));
            continuous.Clear();
            Assert.True(IdleShipTickSkip.CanSkipHandler(part));

            // 8. Subclass of TileStatusHandler / unknown IFixedUpdateableSceneObject never skips.
            var customTile = (CustomTileStatusHandler)RuntimeHelpers.GetUninitializedObject(typeof(CustomTileStatusHandler));
            Assert.False(IdleShipTickSkip.CanSkipHandler(customTile));
            Assert.False(IdleShipTickSkip.CanSkipHandler(new RecordingFixedUpdateable("X", [])));

            // 9. Disable() restores vanilla execution for empty handlers too.
            IdleShipTickSkip.Disable();
            _statusFixedUpdateCalls = 0;
            InvokeFixedUpdate(manager);
            Assert.Equal(2, _statusFixedUpdateCalls);
        }
        finally
        {
            IdleShipTickSkip.Disable();
            counterHarmony.UnpatchAll(TestId + ".counter");
            harmony.UnpatchAll(TestId);
        }
    }

    [Fact]
    public void CoexistsWithStatusTempDisposeWithoutConflict()
    {
        // Zero overlapping patch targets between StatusTempDispose and IdleShipTickSkip.
        HashSet<MethodBase> tempDisposeTargets = StatusTempDispose.Targets.Select(t => (MethodBase)t.Target).ToHashSet();
        foreach ((MethodBase target, _) in IdleShipTickSkip.AllPatches)
        {
            Assert.DoesNotContain(target, tempDisposeTargets);
        }

        var harmony = new Harmony(TestId);
        var stubs = new Harmony(TestId + ".coexist");
        try
        {
            foreach ((MethodInfo target, _) in StatusTempDispose.Targets)
            {
                harmony.Patch(target, transpiler: new HarmonyMethod(typeof(StatusTempDispose), nameof(StatusTempDispose.Transpiler)));
            }
            PatchAll(harmony);
            Assert.True(IdleShipTickSkip.InitializeInstalled(TestId));

            stubs.Patch(AccessTools.Method(typeof(TileStatusEffectDataProvider), "GetBuffs"),
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CoexistBuffsStub)));
            stubs.Patch(AccessTools.Method(typeof(TileStatusEffectDataProvider), "PopulateStatuses",
                [typeof(Status<IntVector2>), typeof(Ship), typeof(Dictionary<StatusType, IStatusLocationInfo>)]),
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CoexistPopulateStub)));
            stubs.Patch(AccessTools.Method(typeof(StatusHandler<IntVector2>), "<Halfling.Scene2D.IFixedUpdateableSceneObject.FixedUpdate>g___GetValueResist|65_1"),
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CoexistResistStub)));
            stubs.Patch(AccessTools.Method(typeof(MultiValueModulatorRules), nameof(MultiValueModulatorRules.ModulateValue)),
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CoexistModulateStub)));
            stubs.Patch(AccessTools.Method(typeof(StatusHandler<IntVector2>), "OnStatusValueModified",
                [typeof(Status<IntVector2>), typeof(float), typeof(StatusList<IntVector2>), typeof(bool)]),
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(CoexistNotifyStub)));

            var statusType = (StatusType)RuntimeHelpers.GetUninitializedObject(typeof(StatusType));
            statusType.ValueModulators = (MultiValueModulatorRules)RuntimeHelpers.GetUninitializedObject(typeof(MultiValueModulatorRules));
            statusType.ValueClampRange = new Range<float>(0f, 10f);
            _coexistStatusType = statusType;

            var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
            var ship = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
            AccessTools.Field(typeof(SceneNode), "_root")!.SetValue(ship, sim);

            // Empty handler with ValueModulators: skipped entirely by IdleShipTickSkip (0 modulation calls).
            TileStatusHandler emptyHandler = CreateModulatedTileHandler(statusType, ship, statusCount: 0, out _);
            // Active handler with 1 status: runs vanilla FixedUpdate -> StatusTempDispose transpiled _ModulateStatusValues.
            TileStatusHandler activeHandler = CreateModulatedTileHandler(statusType, ship, statusCount: 1, out Status<IntVector2>? activeStatus);

            ShipStatusManager manager = CreateStatusManager();
            manager._updateableHandlers.Add(emptyHandler);
            manager._updateableHandlers.Add(activeHandler);

            _coexistModulateCalls = 0;
            _coexistCapturedDict = null;
            InvokeFixedUpdate(manager);

            Assert.Equal(1, _coexistModulateCalls);
            Assert.Equal(4.5f, activeStatus!.Value);
            Assert.NotNull(_coexistCapturedDict);
            Assert.Empty(_coexistCapturedDict); // StatusTempDispose recycled and cleared the TempDictionary.
        }
        finally
        {
            _coexistCapturedDict = null;
            _coexistStatusType = null;
            IdleShipTickSkip.Disable();
            stubs.UnpatchAll(TestId + ".coexist");
            harmony.UnpatchAll(TestId);
        }
    }

    [Fact]
    public void BulletEmitterRegistersLazilyUnregistersWhenDrainedAndHandlesDetachReattachWithOffsets()
    {
        var harmony = new Harmony(TestId);
        try
        {
            PatchAll(harmony);
            Assert.True(IdleShipTickSkip.InitializeInstalled(TestId));

            SimRoot sim = CreateMinimalSimRoot(deltaTime: 0.05f, tick: 10, tValue: 0.25f);
            (Ship shipA, PartsManager partsA) = CreateShipWithParts(sim);
            (Ship shipB, PartsManager partsB) = CreateShipWithParts(sim);

            BulletEmitter emitter = CreateBulletEmitter(shipA, deltaTimeOffset: 0.03f);

            // 1. Attach with empty _bulletOffsets: NOT registered in bucket -1.
            InvokeOnPartAttached(emitter);
            Assert.False(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.False(partsA._updateCallbacks.ContainsKey(-1));

            // 2. Detaching an idle unregistered emitter does NOT throw.
            InvokeOnPartDetaching(emitter);
            Assert.False(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.False(partsA._updateCallbacks.ContainsKey(-1));

            // 3. Reattach idle, then add two offsets through patched BulletEmitter.Emit (first registers, second does NOT double-register).
            InvokeOnPartAttached(emitter);
            Bullet bullet1 = CreateTestBullet(sim, new Vector2(10f, 0f), new Vector2(20f, 0f), speed: 20f);
            Bullet bullet2 = CreateTestBullet(sim, new Vector2(12f, 0f), new Vector2(20f, 0f), speed: 20f);
            InvokePatchedEmitAddingOffset(emitter, bullet1, new Vector2(10f, 0f), deltaTimeOffset: 0.02f);
            Assert.True(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.Single(partsA._updateCallbacks[-1].Callbacks);

            InvokePatchedEmitAddingOffset(emitter, bullet2, new Vector2(12f, 0f), deltaTimeOffset: 0.08f);
            Assert.Single(partsA._updateCallbacks[-1].Callbacks);

            // 4. First Update drains bullet1 (0.02 <= 0.05) while bullet2 remains (0.08 - 0.05 = 0.03 > 0): stays registered!
            InvokeUpdateBucketMinusOne(partsA, sim);
            Assert.True(bullet1.RenderingEnabled);
            Assert.False(bullet2.RenderingEnabled);
            Assert.True(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.Single(partsA._updateCallbacks[-1].Callbacks);

            // 5. Detach from Ship A WITH bullet2 still outstanding -> unregisters from Ship A cleanly.
            InvokeOnPartDetaching(emitter);
            Assert.False(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.False(partsA._updateCallbacks.ContainsKey(-1));
            // Second detach must NOT throw (no double-unregister!).
            InvokeOnPartDetaching(emitter);

            // 6. Reattach to Ship B WITH bullet2 still outstanding -> immediately registers on Ship B!
            AttachEmitterToShip(emitter, shipB);
            InvokeOnPartAttached(emitter);
            Assert.True(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.Single(partsB._updateCallbacks[-1].Callbacks);

            // 7. Update on Ship B drains bullet2 -> auto-unregisters from Ship B!
            InvokeUpdateBucketMinusOne(partsB, sim);
            Assert.True(bullet2.RenderingEnabled);
            Assert.False(IdleShipTickSkip.IsEmitterRegistered(emitter));
            Assert.False(partsB._updateCallbacks.ContainsKey(-1));

            // 8. Final detach from Ship B does NOT throw.
            InvokeOnPartDetaching(emitter);
            Assert.False(partsB._updateCallbacks.ContainsKey(-1));

            // 9. Reattach idle, then call Disable() -> restores vanilla registration so vanilla OnPartDetaching after unpatch succeeds!
            InvokeOnPartAttached(emitter);
            Assert.False(partsB._updateCallbacks.ContainsKey(-1));
            IdleShipTickSkip.Disable();
            Assert.Single(partsB._updateCallbacks[-1].Callbacks);
            harmony.UnpatchAll(TestId);
            InvokeOnPartDetaching(emitter); // vanilla unregister succeeds without InvalidOperationException!
            Assert.False(partsB._updateCallbacks.ContainsKey(-1));
        }
        finally
        {
            IdleShipTickSkip.Disable();
            harmony.UnpatchAll(TestId);
        }
    }

    [Fact]
    public void BulletEmitterPreservesExactVelocityResetAndSameFrameInterpolationParityWithVanilla()
    {
        // Run vanilla first (no patch).
        (Vector2 offsetVel, Vector2 resetVel, bool renderBefore, bool renderAfter, bool interpAfter, Vector2 startLoc, Direction startRot) vanilla =
            RunBulletOffsetScenario(patched: false);

        // Run with IdleShipTickSkip active.
        (Vector2 offsetVel, Vector2 resetVel, bool renderBefore, bool renderAfter, bool interpAfter, Vector2 startLoc, Direction startRot) patched =
            RunBulletOffsetScenario(patched: true);

        Assert.False(vanilla.renderBefore);
        Assert.True(vanilla.renderAfter);
        Assert.True(vanilla.interpAfter);

        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.offsetVel.X), BitConverter.SingleToInt32Bits(patched.offsetVel.X));
        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.offsetVel.Y), BitConverter.SingleToInt32Bits(patched.offsetVel.Y));
        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.resetVel.X), BitConverter.SingleToInt32Bits(patched.resetVel.X));
        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.resetVel.Y), BitConverter.SingleToInt32Bits(patched.resetVel.Y));
        Assert.Equal(vanilla.renderBefore, patched.renderBefore);
        Assert.Equal(vanilla.renderAfter, patched.renderAfter);
        Assert.Equal(vanilla.interpAfter, patched.interpAfter);
        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.startLoc.X), BitConverter.SingleToInt32Bits(patched.startLoc.X));
        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.startLoc.Y), BitConverter.SingleToInt32Bits(patched.startLoc.Y));
        Assert.Equal(BitConverter.SingleToInt32Bits(vanilla.startRot), BitConverter.SingleToInt32Bits(patched.startRot));
    }

    private static (Vector2 OffsetVel, Vector2 ResetVel, bool RenderBefore, bool RenderAfter, bool InterpAfter, Vector2 StartLoc, Direction StartRot)
        RunBulletOffsetScenario(bool patched)
    {
        var harmony = new Harmony(TestId);
        try
        {
            if (patched)
            {
                PatchAll(harmony);
                Assert.True(IdleShipTickSkip.InitializeInstalled(TestId));
            }

            SimRoot sim = CreateMinimalSimRoot(deltaTime: 0.04f, tick: 42, tValue: 0.35f);
            (Ship ship, PartsManager parts) = CreateShipWithParts(sim);
            BulletEmitter emitter = CreateBulletEmitter(ship, deltaTimeOffset: 0.025f);

            InvokeOnPartAttached(emitter);
            if (patched)
            {
                Assert.False(parts._updateCallbacks.ContainsKey(-1));
            }
            else
            {
                Assert.Single(parts._updateCallbacks[-1].Callbacks);
            }

            var initialVelocity = new Vector2(36f, -12f);
            var initialLocation = new Vector2(5f, 7f);
            Bullet bullet = CreateTestBullet(sim, initialLocation, initialVelocity, speed: 30f, rotation: (Direction)0.4f);
            bullet.Physics.Interpolate = false;

            InvokeAddFakeEmissionTimeOffset(emitter, bullet, new Vector2(6.25f, 7.5f), deltaTimeOffset: 0.025f);
            if (patched)
            {
                IdleShipTickSkip.BulletEmitterEmitHook.Finalizer(emitter);
                Assert.Single(parts._updateCallbacks[-1].Callbacks);
            }

            Vector2 offsetVel = bullet.Physics.LinearVelocity;
            bool renderBefore = bullet.RenderingEnabled;

            // FixedUpdate step on BulletPhysics fires AfterFixedUpdate -> _ResetBulletVelocity restores exact velocity.
            ((IFixedUpdateableSceneObject)bullet.Physics).FixedUpdate(sim.FixedUpdater, sim);
            Vector2 resetVel = bullet.Physics.LinearVelocity;

            // Same-frame bucket -1 Update computes interpolation from InitialPosition and re-enables rendering.
            InvokeUpdateBucketMinusOne(parts, sim);

            if (patched)
            {
                Assert.False(parts._updateCallbacks.ContainsKey(-1));
            }
            else
            {
                Assert.Single(parts._updateCallbacks[-1].Callbacks);
            }

            return (offsetVel, resetVel, renderBefore, bullet.RenderingEnabled, bullet.Physics.Interpolate, bullet.Physics._startLoc, bullet.Physics._startRot);
        }
        finally
        {
            IdleShipTickSkip.Disable();
            harmony.UnpatchAll(TestId);
        }
    }

    // ---- Helpers ----------------------------------------------------------------------------------------------------

    private static void PatchAll(Harmony harmony)
    {
        foreach ((MethodBase target, Type patch) in IdleShipTickSkip.AllPatches)
        {
            harmony.Patch(
                target,
                Hook(patch, "Prefix"),
                Hook(patch, "Postfix"),
                Hook(patch, "Transpiler"),
                Hook(patch, "Finalizer"));
        }
    }

    private static HarmonyMethod? Hook(Type patch, string name) =>
        patch.GetMethod(name, BindingFlags.Public | BindingFlags.Static) is { } m ? new HarmonyMethod(m) : null;

    private static void AssertMutatedIlThrows(MethodInfo target, Action<List<CodeInstruction>> runTranspiler)
    {
        List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
        code.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => runTranspiler(code));
    }

    private static ShipStatusManager CreateStatusManager()
    {
        var manager = (ShipStatusManager)RuntimeHelpers.GetUninitializedObject(typeof(ShipStatusManager));
        AccessTools.Field(typeof(SceneComponent), "_fuFields")!.SetValue(manager, new SceneComponent.FixedUpdateFields());
        AccessTools.Field(typeof(ShipStatusManager), "_tileHandlers")!.SetValue(manager, new Dictionary<StatusType, TileStatusHandler>());
        AccessTools.Field(typeof(ShipStatusManager), "_partHandlers")!.SetValue(manager, new Dictionary<StatusType, PartStatusHandler>());
        AccessTools.Field(typeof(ShipStatusManager), "_updateableHandlers")!.SetValue(manager, new List<IFixedUpdateableSceneObject>());
        AccessTools.Field(typeof(ShipStatusManager), "_pendingUpdateableHandlers")!.SetValue(manager, new List<IFixedUpdateableSceneObject>());
        manager.FixedUpdateBucket = 6;
        return manager;
    }

    private static void InvokeFixedUpdate(ShipStatusManager manager)
    {
        var updater = new FixedUpdater(1f / 30f);
        var root = (SceneRoot)RuntimeHelpers.GetUninitializedObject(typeof(SceneRoot));
        IdleShipTickSkip.ShipStatusManagerFixedUpdateTarget.Invoke(manager, [updater, root]);
    }

    private static TileStatusHandler CreateEmptyTileHandler()
    {
        var handler = (TileStatusHandler)RuntimeHelpers.GetUninitializedObject(typeof(TileStatusHandler));
        AccessTools.Field(typeof(StatusHandler<IntVector2>), "_expiryTracker")!.SetValue(handler, new StatusExpiryTracker<IntVector2>());
        AccessTools.Field(typeof(StatusHandler<IntVector2>), "_effectApplicator")!
            .SetValue(handler, RuntimeHelpers.GetUninitializedObject(typeof(StatusEffectApplicator<IntVector2>)));
        AccessTools.Field(typeof(StatusHandler<IntVector2>), "<BoundsTracker>k__BackingField")!
            .SetValue(handler, new StatusBoundsTracker((Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship))));
        AccessTools.Field(typeof(TileStatusHandler), "_statusesToTransfer")!
            .SetValue(handler, new Dictionary<IntVector2, List<Status<IntVector2>>>());
        SetStatusCount(handler, 0);
        return handler;
    }

    private static PartStatusHandler CreateEmptyPartHandler()
    {
        var handler = (PartStatusHandler)RuntimeHelpers.GetUninitializedObject(typeof(PartStatusHandler));
        AccessTools.Field(typeof(StatusHandler<Part>), "_expiryTracker")!.SetValue(handler, new StatusExpiryTracker<Part>());
        AccessTools.Field(typeof(StatusHandler<Part>), "_effectApplicator")!
            .SetValue(handler, RuntimeHelpers.GetUninitializedObject(typeof(StatusEffectApplicator<Part>)));
        AccessTools.Field(typeof(StatusHandler<Part>), "<BoundsTracker>k__BackingField")!
            .SetValue(handler, new StatusBoundsTracker((Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship))));
        SetStatusCount(handler, 0);
        return handler;
    }

    private static TileStatusHandler CreateModulatedTileHandler(StatusType type, Ship ship, int statusCount, out Status<IntVector2>? status)
    {
        TileStatusHandler handler = CreateEmptyTileHandler();
        var store = new StatusStore<IntVector2>(type);
        status = null;
        if (statusCount > 0)
        {
            status = new Status<IntVector2>(new IntVector2(2, 3), default, default, 2.5f);
            store.GetOrCreateStatusList(status.Location).Add(status, silent: true);
        }
        AccessTools.Field(typeof(StatusHandler<IntVector2>), "<StatusType>k__BackingField")!.SetValue(handler, type);
        AccessTools.Field(typeof(StatusHandler<IntVector2>), "<Store>k__BackingField")!.SetValue(handler, store);
        AccessTools.Field(typeof(StatusHandler<IntVector2>), "Ship")!.SetValue(handler, ship);
        AccessTools.Field(typeof(StatusEffectApplicator<IntVector2>), "<EffectDataProvider>k__BackingField")!
            .SetValue(handler._effectApplicator, RuntimeHelpers.GetUninitializedObject(typeof(TileStatusEffectDataProvider)));
        SetStatusCount(handler, statusCount);
        return handler;
    }

    private static void SetStatusCount<TLocation>(StatusHandler<TLocation> handler, int count)
        where TLocation : notnull =>
        AccessTools.Field(typeof(StatusHandler<TLocation>), "<StatusCount>k__BackingField")!.SetValue(handler, count);

    private static int ComputeIntegrityHash(ShipStatusManager manager)
    {
        IntegrityHash hash = IntegrityHash.Alloc();
        try
        {
            manager.GetIntegrityHash(hash);
            return hash.Hash;
        }
        finally
        {
            hash.Release();
        }
    }

    private static SimRoot CreateMinimalSimRoot(float deltaTime, int tick, float tValue)
    {
        var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
        var clock = new Clock();
        clock.Advance(deltaTime);
        var fixedUpdater = new FixedUpdater(1f / 30f)
        {
            AccumulatedTime = (1f / 30f) * tValue,
        };
        sim.Clock = clock;
        AccessTools.Field(typeof(SceneRoot), "<FixedUpdater>k__BackingField")!.SetValue(sim, fixedUpdater);
        sim.Tick = tick;
        AccessTools.Field(typeof(SceneNode), "_root")!.SetValue(sim, sim);
        return sim;
    }

    private static (Ship Ship, PartsManager Parts) CreateShipWithParts(SimRoot sim)
    {
        var ship = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        AccessTools.Field(typeof(SceneNode), "_components")!.SetValue(ship, new List<SceneComponent>());
        AccessTools.Field(typeof(SceneNode), "<Components>k__BackingField")!.SetValue(ship, new SceneNode.NodeComponents(ship));
        AccessTools.Field(typeof(SceneNode), "_root")!.SetValue(ship, sim);

        var parts = (PartsManager)RuntimeHelpers.GetUninitializedObject(typeof(PartsManager));
        AccessTools.Field(typeof(PartsManager), "_updateCallbacks")!.SetValue(parts, new SortedDictionary<int, PartsManager.UpdateCallbacks>());
        AccessTools.Field(typeof(SimpleShipComponent), "<Ship>k__BackingField")!.SetValue(parts, ship);
        AccessTools.Field(typeof(Ship), "<Parts>k__BackingField")!.SetValue(ship, parts);
        return (ship, parts);
    }

    private static BulletEmitter CreateBulletEmitter(Ship ship, float deltaTimeOffset)
    {
        var emitter = (BulletEmitter)RuntimeHelpers.GetUninitializedObject(typeof(BulletEmitter));
        AccessTools.Field(typeof(BulletEmitter), "_bulletOffsets")!.SetValue(emitter, new List<BulletEmitter.BulletOffsetData>());
        AccessTools.Field(typeof(Emitter), "_deltaTimeOffset")!.SetValue(emitter, deltaTimeOffset);
        AttachEmitterToShip(emitter, ship);
        return emitter;
    }

    private static void AttachEmitterToShip(BulletEmitter emitter, Ship ship)
    {
        var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
        part.p_ship = ship;
        ((Part.IPartComponentMethods)emitter).SetAttachedPart(part);
    }

    private static Bullet CreateTestBullet(SimRoot sim, Vector2 location, Vector2 velocity, float speed, Direction rotation = default)
    {
        var bullet = (Bullet)RuntimeHelpers.GetUninitializedObject(typeof(Bullet));
        AccessTools.Field(typeof(SceneNode), "_root")!.SetValue(bullet, sim);
        AccessTools.Field(typeof(Bullet), "<Speed>k__BackingField")!.SetValue(bullet, speed);
        bullet.p_rotation = rotation;
        bullet.RenderingEnabled = true;

        var physics = (TestBulletPhysics)RuntimeHelpers.GetUninitializedObject(typeof(TestBulletPhysics));
        AccessTools.Field(typeof(SceneComponent), "_fuFields")!.SetValue(physics, new SceneComponent.FixedUpdateFields());
        AccessTools.Field(typeof(SceneComponent), "_updateFields")!.SetValue(physics, new SceneComponent.UpdateFields());
        AccessTools.Field(typeof(BulletPhysics), "<Bullet>k__BackingField")!.SetValue(physics, bullet);
        AccessTools.Field(typeof(SceneComponent), "_node")!.SetValue(physics, bullet);
        physics.Location = location;
        physics.Rotation = rotation;
        physics.LinearVelocity = velocity;
        ((BulletPhysics.IBulletMembers)bullet).Physics = physics;
        return bullet;
    }

    private static void InvokeOnPartAttached(BulletEmitter emitter) =>
        IdleShipTickSkip.BulletEmitterOnPartAttachedTarget.Invoke(emitter, null);

    private static void InvokeOnPartDetaching(BulletEmitter emitter) =>
        IdleShipTickSkip.BulletEmitterOnPartDetachingTarget.Invoke(emitter, null);

    private static void InvokeAddFakeEmissionTimeOffset(BulletEmitter emitter, Bullet bullet, Vector2 worldSpawnLoc, float deltaTimeOffset)
    {
        AccessTools.Field(typeof(Emitter), "_deltaTimeOffset")!.SetValue(emitter, deltaTimeOffset);
        MethodInfo addOffset = typeof(BulletEmitter).GetMethod("<Emit>g___AddFakeEmissionTimeOffset|7_0", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Type closureType = addOffset.GetParameters()[1].ParameterType.GetElementType()!;
        object closure = Activator.CreateInstance(closureType)!;
        AccessTools.Field(closureType, "<>4__this")!.SetValue(closure, emitter);
        AccessTools.Field(closureType, "worldSpawnLoc")!.SetValue(closure, worldSpawnLoc);
        addOffset.Invoke(emitter, [bullet, closure]);
    }

    private static void InvokePatchedEmitAddingOffset(BulletEmitter emitter, Bullet bullet, Vector2 worldSpawnLoc, float deltaTimeOffset)
    {
        var stubHarmony = new Harmony(TestId + ".emitstub");
        _pendingEmitAction = e => InvokeAddFakeEmissionTimeOffset(e, bullet, worldSpawnLoc, deltaTimeOffset);
        try
        {
            stubHarmony.Patch(IdleShipTickSkip.BulletEmitterEmitTarget,
                prefix: new HarmonyMethod(typeof(IdleShipTickSkipTests), nameof(EmitOffsetStubPrefix)));
            IdleShipTickSkip.BulletEmitterEmitTarget.Invoke(emitter, [0f]);
        }
        finally
        {
            _pendingEmitAction = null;
            stubHarmony.UnpatchAll(TestId + ".emitstub");
        }
    }

    private static void InvokeUpdateBucketMinusOne(PartsManager parts, SceneRoot root)
    {
        Assert.True(parts._updateCallbacks.TryGetValue(-1, out PartsManager.UpdateCallbacks? callbacks));
        MethodInfo update = typeof(PartsManager.UpdateCallbacks).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)!;
        update.Invoke(callbacks, [root]);
    }

    // ---- Test doubles & Harmony stubs -------------------------------------------------------------------------------

    private sealed class RecordingFixedUpdateable(string name, List<string> log) : IFixedUpdateableSceneObject
    {
        public void FixedUpdate(FixedUpdater fixedUpdater, SceneRoot root) => log.Add(name);
    }

    private sealed class CustomTileStatusHandler : TileStatusHandler
    {
        public CustomTileStatusHandler(StatusType statusType, Ship ship)
            : base(statusType, ship)
        {
        }
    }

    private sealed class TestBulletPhysics : BulletPhysics
    {
        public TestBulletPhysics()
            : base(null!, null!, null!, default, default)
        {
        }

        public override void FixedUpdate(FixedUpdater fixedUpdater, SceneRoot root)
        {
        }

        public override Halfling.Physics2D.Dynamics.Body CreateBody(Vector2 pos, Direction rot) =>
            throw new NotSupportedException();
    }

    [ThreadStatic] private static int _statusFixedUpdateCalls;
    [ThreadStatic] private static int _coexistModulateCalls;
    [ThreadStatic] private static Dictionary<StatusType, IStatusLocationInfo>? _coexistCapturedDict;
    [ThreadStatic] private static StatusType? _coexistStatusType;
    [ThreadStatic] private static Action<BulletEmitter>? _pendingEmitAction;

    public static bool EmitOffsetStubPrefix(BulletEmitter __instance)
    {
        _pendingEmitAction?.Invoke(__instance);
        return false;
    }

    public static bool CountStatusFixedUpdatePrefix()
    {
        _statusFixedUpdateCalls++;
        return false;
    }

    public static bool CoexistBuffsStub(ref IReadOnlyDictionary<BuffType, float>? __result)
    {
        __result = null;
        return false;
    }

    public static bool CoexistPopulateStub(object[] __args)
    {
        var dict = (Dictionary<StatusType, IStatusLocationInfo>)__args[2];
        _coexistCapturedDict = dict;
        dict.Add(_coexistStatusType!, null!);
        return false;
    }

    public static bool CoexistResistStub(ref float __result)
    {
        __result = 0f;
        return false;
    }

    public static bool CoexistModulateStub(ValueModulationData data, ref float __result)
    {
        _coexistModulateCalls++;
        __result = data.Value + 2f;
        return false;
    }

    public static bool CoexistNotifyStub() => false;
}
