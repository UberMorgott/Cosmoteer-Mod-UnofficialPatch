using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Cosmoteer.Game;
using Cosmoteer.Modes;
using Cosmoteer.Resources;
using Cosmoteer.Ships;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.MediaEffects;
using Halfling.Geometry;
using Halfling.Geometry.Containers2D;
using Halfling.Performance;
using Halfling.Pooling;
using Halfling.Scene2D;
using Halfling.Timing;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

/// <summary>Runs alone: temporarily spies on pooled collection deinitializers and patches real game methods.</summary>
[CollectionDefinition(nameof(NonSimUpdateAllocTests), DisableParallelization = true)]
public sealed class NonSimUpdateAllocSerial;

[Collection(nameof(NonSimUpdateAllocTests))]
public sealed class NonSimUpdateAllocTests
{
    private const string TestId = "morgott.unofficialpatch.tests.nonsimupdatealloc";

    private static readonly MethodInfo FastParallelFor7 = AccessTools.Method(
        typeof(FastParallel),
        nameof(FastParallel.For),
        [typeof(int), typeof(int), typeof(FastParallelAction), typeof(object), typeof(bool), typeof(int?), typeof(string)])
        ?? throw new MissingMethodException(nameof(FastParallel), nameof(FastParallel.For));

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(NonSimUpdateAlloc.IsRequested("0"));
        Assert.True(NonSimUpdateAlloc.IsRequested(null));
        Assert.True(NonSimUpdateAlloc.IsRequested("1"));
        Assert.Equal(3, NonSimUpdateAlloc.Targets.Length);
        Assert.Equal(3, NonSimUpdateAlloc.Patches.Length);
        Assert.All(NonSimUpdateAlloc.Targets, t =>
        {
            Assert.False(SharedGenericRetarget.IsShared(t.Target));
            Assert.Empty(Patcher.FindR2RInliners(t.Target));
        });
    }

    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        // 1. ShipPrimitiveBatch.Update: replaced by zero-alloc pooled FastParallel.For helper call.
        List<CodeInstruction> batchCode = NonSimUpdateAlloc.Transpiler(
            PatchProcessor.GetOriginalInstructions(NonSimUpdateAlloc.ShipPrimitiveBatchUpdate),
            NonSimUpdateAlloc.ShipPrimitiveBatchUpdate,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(4, batchCode.Count);
        Assert.True(batchCode[2].Calls(AccessTools.Method(typeof(NonSimUpdateAlloc), nameof(NonSimUpdateAlloc.UpdateShipPrimitiveBatch))));
        Assert.DoesNotContain(batchCode, ci => ci.opcode == OpCodes.Newobj);

        // 2. BatchedArcShieldRenderer.Update: wrapped with null-guarded TempList<ArcShieldEffect>.Dispose().
        List<CodeInstruction> arcOrig = PatchProcessor.GetOriginalInstructions(NonSimUpdateAlloc.BatchedArcShieldUpdate);
        List<CodeInstruction> arcCode = NonSimUpdateAlloc.Transpiler(
            PatchProcessor.GetOriginalInstructions(NonSimUpdateAlloc.BatchedArcShieldUpdate),
            NonSimUpdateAlloc.BatchedArcShieldUpdate,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(arcOrig.Count + 6, arcCode.Count);
        Assert.Contains(arcCode[2].blocks, b => b.blockType == ExceptionBlockType.BeginExceptionBlock);
        Assert.Contains(arcCode, ci => ci.opcode == OpCodes.Callvirt
            && ci.operand is MethodInfo { Name: nameof(IDisposable.Dispose) } m
            && m.DeclaringType == typeof(TempList<ArcShieldEffect>));

        // 3. SimNuggetManager.Update: new HashSet<Nugget>() replaced by TempHashSet<Nugget>.Alloc() + try/finally Dispose.
        List<CodeInstruction> nuggetOrig = PatchProcessor.GetOriginalInstructions(NonSimUpdateAlloc.SimNuggetUpdate);
        List<CodeInstruction> nuggetCode = NonSimUpdateAlloc.Transpiler(
            PatchProcessor.GetOriginalInstructions(NonSimUpdateAlloc.SimNuggetUpdate),
            NonSimUpdateAlloc.SimNuggetUpdate,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(nuggetOrig.Count + 6, nuggetCode.Count);
        Assert.DoesNotContain(nuggetCode, ci => ci.opcode == OpCodes.Newobj
            && ci.operand is ConstructorInfo { DeclaringType: { } dt } && dt == typeof(HashSet<Nugget>));
        Assert.Contains(nuggetCode, ci => ci.opcode == OpCodes.Call
            && ci.operand is MethodInfo { Name: nameof(TempHashSet<Nugget>.Alloc) } m
            && m.DeclaringType == typeof(TempHashSet<Nugget>));
        Assert.Contains(nuggetCode, ci => ci.opcode == OpCodes.Callvirt
            && ci.operand is MethodInfo { Name: nameof(IDisposable.Dispose) } m
            && m.DeclaringType == typeof(TempHashSet<Nugget>));
        var earlyRet = Assert.IsType<Label>(nuggetCode[32].operand);
        Assert.Contains(earlyRet, nuggetCode[^1].labels);
        Assert.Equal(OpCodes.Ret, nuggetCode[^1].opcode);
    }

    [Fact]
    public void TranspilersRejectChangedIl()
    {
        foreach ((MethodInfo target, _) in NonSimUpdateAlloc.Targets)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            Assert.Throws<InvalidOperationException>(() =>
                NonSimUpdateAlloc.Transpiler(code, target, new DynamicMethod("x", null, null).GetILGenerator()).ToList());
        }
    }

    [Fact]
    public void ShipPrimitiveBatchUpdateUsesPooledFastParallelWithZeroAlloc()
    {
        var patch = new Harmony(TestId + ".batch");
        var spy = new Harmony(TestId + ".batch.spy");
        try
        {
            MethodInfo incompatible = AccessTools.Method(typeof(BaseQuadEffectRules), nameof(BaseQuadEffectRules.IsIncompatibleWithSettings));
            MethodInfo rebound = AccessTools.Method(typeof(SceneComponent), nameof(SceneComponent.SetNeedsReBoundThreadSafe));
            MethodInfo updateEffect = AccessTools.Method(typeof(BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>),
                nameof(BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.UpdateEffect));
            foreach (MethodInfo stub in new[] { incompatible, rebound, updateEffect, FastParallelFor7 })
            {
                Assert.True(Patcher.TryDisableInlining(stub, out string? err), err);
            }

            spy.Patch(incompatible, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(IncompatibleStub)));
            spy.Patch(rebound, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(CountReBoundThreadSafe)));
            spy.Patch(updateEffect, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(RecordUpdateEffect)));
            spy.Patch(FastParallelFor7, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(SpyFastParallelFor)));
            patch.Patch(NonSimUpdateAlloc.ShipPrimitiveBatchUpdate,
                transpiler: new HarmonyMethod(typeof(NonSimUpdateAlloc), nameof(NonSimUpdateAlloc.Transpiler)));

            Action<SceneRoot> invokeUpdate = CreateShipPrimitiveBatch(out SimRoot sim, out PartQuadEffect[] effects);

            // 1. Incompatible settings: skips re-bound, FastParallel.For, and all effects.
            _incompatible = true;
            _reboundCount = 0;
            _fastParallelCount = 0;
            _updatedEffects = [];
            invokeUpdate(sim);
            Assert.Equal(0, _reboundCount);
            Assert.Equal(0, _fastParallelCount);
            Assert.Empty(_updatedEffects);

            // 2. Compatible settings: re-bounds thread-safely, calls vanilla FastParallel.For args, clears pooled state.
            _incompatible = false;
            _captureFastParallelArgs = true;
            _splitIntoSingleElementBatches = true;
            invokeUpdate(sim);
            Assert.Equal(1, _reboundCount);
            Assert.Equal(1, _fastParallelCount);
            Assert.Equal(new (object, SceneRoot)[] { (effects[0], sim), (effects[1], sim), (effects[2], sim) }, _updatedEffects);
            Assert.NotNull(_lastFastParallelArgs);
            FastParallelCall call = _lastFastParallelArgs!;
            Assert.Equal(0, call.From);
            Assert.Equal(3, call.To);
            Assert.Same(NonSimUpdateAlloc.ShipBatchUpdateAction, call.Body);
            NonSimUpdateAlloc.ShipBatchUpdateState state = Assert.IsType<NonSimUpdateAlloc.ShipBatchUpdateState>(call.Data);
            Assert.Null(state.Batch);
            Assert.Null(state.Root);
            Assert.False(call.CopyStackData);
            Assert.Null(call.BatchSize);
            Assert.Equal("Update", call.ProfilerName);

            // 3. Exception inside UpdateEffect: finally still clears refs and returns pooled state cleanly.
            _throwOnEffect = effects[1];
            _lastFastParallelArgs = null;
            Assert.Throws<InvalidOperationException>(() => invokeUpdate(sim));
            Assert.NotNull(_lastFastParallelArgs);
            NonSimUpdateAlloc.ShipBatchUpdateState thrownState = Assert.IsType<NonSimUpdateAlloc.ShipBatchUpdateState>(
                _lastFastParallelArgs!.Data);
            Assert.Null(thrownState.Batch);
            Assert.Null(thrownState.Root);
            _throwOnEffect = null;

            // 4. Zero-allocation check across 10,000 warm invocations (no closure, no FastParallelAction delegate).
            _captureFastParallelArgs = false;
            _splitIntoSingleElementBatches = false;
            _updatedEffects = null;
            invokeUpdate(sim); // warm JIT + thread-local pool slot
            _fastParallelCount = 0;
            _updateEffectCalls = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            const int iterations = 10_000;
            for (int i = 0; i < iterations; i++)
            {
                invokeUpdate(sim);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(iterations, _fastParallelCount);
            Assert.Equal(iterations * 3, _updateEffectCalls);
            Assert.InRange(allocated, 0, 256);

            // 5. Concurrent outer bucket 12 batches: each checks out its own pooled state with zero cross-batch bleed.
            const int concurrentBatches = 4;
            var invokes = new Action<SceneRoot>[concurrentBatches];
            var sims = new SimRoot[concurrentBatches];
            var batchEffects = new PartQuadEffect[concurrentBatches][];
            for (int b = 0; b < concurrentBatches; b++)
            {
                invokes[b] = CreateShipPrimitiveBatch(out sims[b], out batchEffects[b]);
            }
            var concurrentRecorded = new ConcurrentDictionary<object, SceneRoot>();
            var concurrentStates = new ConcurrentBag<object>();
            _concurrentRecorded = concurrentRecorded;
            _concurrentStates = concurrentStates;
            using var barrier = new Barrier(concurrentBatches);
            _fastParallelBarrier = barrier;
            Thread[] threads = new Thread[concurrentBatches];
            Exception?[] threadErrors = new Exception?[concurrentBatches];
            for (int b = 0; b < concurrentBatches; b++)
            {
                int idx = b;
                threads[b] = new Thread(() =>
                {
                    try { invokes[idx](sims[idx]); }
                    catch (Exception ex) { threadErrors[idx] = ex; }
                });
                threads[b].Start();
            }
            for (int b = 0; b < concurrentBatches; b++)
            {
                Assert.True(threads[b].Join(TimeSpan.FromSeconds(10)));
                Assert.Null(threadErrors[b]);
            }

            Assert.Equal(concurrentBatches, concurrentStates.Distinct(ReferenceEqualityComparer.Instance).Count());
            foreach (object obj in concurrentStates)
            {
                NonSimUpdateAlloc.ShipBatchUpdateState pooled = Assert.IsType<NonSimUpdateAlloc.ShipBatchUpdateState>(obj);
                Assert.Null(pooled.Batch);
                Assert.Null(pooled.Root);
            }
            for (int b = 0; b < concurrentBatches; b++)
            {
                foreach (PartQuadEffect effect in batchEffects[b])
                {
                    Assert.True(concurrentRecorded.TryGetValue(effect, out SceneRoot? recordedRoot));
                    Assert.Same(sims[b], recordedRoot);
                }
            }
        }
        finally
        {
            _incompatible = false;
            _updatedEffects = null;
            _captureFastParallelArgs = false;
            _lastFastParallelArgs = null;
            _splitIntoSingleElementBatches = false;
            _throwOnEffect = null;
            _concurrentRecorded = null;
            _concurrentStates = null;
            _fastParallelBarrier = null;
            patch.UnpatchAll(TestId + ".batch");
            spy.UnpatchAll(TestId + ".batch.spy");
        }
    }

    private static Action<SceneRoot> CreateShipPrimitiveBatch(out SimRoot sim, out PartQuadEffect[] effects)
    {
        sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
        var ship = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        AccessTools.Field(typeof(SceneNode), "_root").SetValue(ship, sim);
        var rules = (PartQuadEffectRules)RuntimeHelpers.GetUninitializedObject(typeof(PartQuadEffectRules));

        var batch = (BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.ShipPrimitiveBatch)
            RuntimeHelpers.GetUninitializedObject(typeof(BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.ShipPrimitiveBatch));
        AccessTools.Field(batch.GetType(), "<Ship>k__BackingField").SetValue(batch, ship);
        AccessTools.Field(batch.GetType(), "<Rules>k__BackingField").SetValue(batch, rules);

        effects =
        [
            (PartQuadEffect)RuntimeHelpers.GetUninitializedObject(typeof(PartQuadEffect)),
            (PartQuadEffect)RuntimeHelpers.GetUninitializedObject(typeof(PartQuadEffect)),
            (PartQuadEffect)RuntimeHelpers.GetUninitializedObject(typeof(PartQuadEffect)),
        ];
        var handles = new List<BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.ShipPrimitiveBatch.ModifiableEffectHandle>
        {
            new(batch, effects[0]),
            new(batch, effects[1]),
            new(batch, effects[2]),
        };
        AccessTools.Field(batch.GetType(), "_handles").SetValue(batch, handles);

        return (Action<SceneRoot>)Delegate.CreateDelegate(
            typeof(Action<SceneRoot>), batch, NonSimUpdateAlloc.ShipPrimitiveBatchUpdate);
    }

    [Fact]
    public void ArcShieldUpdateRecyclesTempListOnFinishedNormalAndThrow()
    {
        var patch = new Harmony(TestId + ".arc");
        var spy = new Harmony(TestId + ".arc.spy");
        using IDisposable poolSpy = CountRecycles<TempList<ArcShieldEffect>>(static () => TempList<ArcShieldEffect>.Alloc().Dispose());
        try
        {
            MethodInfo arcUpdate = AccessTools.Method(typeof(ArcShieldEffect), "Update", [typeof(bool).MakeByRefType()]);
            MethodInfo arcOnFinished = AccessTools.Method(typeof(ArcShieldEffect), "OnFinished");
            MethodInfo rebound = AccessTools.Method(typeof(SceneComponent), nameof(SceneComponent.SetNeedsReBound));
            foreach (MethodInfo stub in new[] { arcUpdate, arcOnFinished, rebound })
            {
                Assert.True(Patcher.TryDisableInlining(stub, out string? err), err);
            }

            spy.Patch(arcUpdate, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(ArcUpdateStub)));
            spy.Patch(arcOnFinished, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(ArcOnFinishedStub)));
            spy.Patch(rebound, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(CountReBound)));
            patch.Patch(NonSimUpdateAlloc.BatchedArcShieldUpdate,
                transpiler: new HarmonyMethod(typeof(NonSimUpdateAlloc), nameof(NonSimUpdateAlloc.Transpiler)));

            var renderer = (ArcShieldEffect.BatchedArcShieldRenderer)
                RuntimeHelpers.GetUninitializedObject(typeof(ArcShieldEffect.BatchedArcShieldRenderer));
            var a0 = (ArcShieldEffect)RuntimeHelpers.GetUninitializedObject(typeof(ArcShieldEffect));
            var a1 = (ArcShieldEffect)RuntimeHelpers.GetUninitializedObject(typeof(ArcShieldEffect));
            var a2 = (ArcShieldEffect)RuntimeHelpers.GetUninitializedObject(typeof(ArcShieldEffect));
            AccessTools.Field(typeof(ArcShieldEffect.BatchedArcShieldRenderer), "_effects")
                .SetValue(renderer, new List<ArcShieldEffect> { a0, a1, a2 });
            var invokeUpdate = (Action<SceneRoot>)Delegate.CreateDelegate(
                typeof(Action<SceneRoot>), renderer, NonSimUpdateAlloc.BatchedArcShieldUpdate);
            var root = (SceneRoot)RuntimeHelpers.GetUninitializedObject(typeof(SceneRoot));

            // 1. None finished: never allocates or recycles TempList.
            _disposes = 0;
            _reboundCount = 0;
            _finishedArcs = [];
            _arcFinishedSet = [];
            _arcThrowOnUpdate = null;
            _throwOnArcFinished = false;
            invokeUpdate(root);
            Assert.Equal(0, _disposes);
            Assert.Empty(_finishedArcs);
            Assert.Equal(1, _reboundCount);

            // 2. Two finished: invokes OnFinished in order and recycles TempList once.
            _arcFinishedSet = [a0, a2];
            invokeUpdate(root);
            Assert.Equal(new[] { a0, a2 }, _finishedArcs);
            Assert.Equal(1, _disposes);
            Assert.Equal(2, _reboundCount);

            // 3. Throws after TempList was allocated on a0: TempList still recycled.
            _arcFinishedSet = [a0];
            _arcThrowOnUpdate = a1;
            Assert.Throws<InvalidOperationException>(() => invokeUpdate(root));
            Assert.Equal(2, _disposes);

            // 4. Throws before any TempList allocation (tempList == null): real exception propagates without NRE.
            _arcFinishedSet = [];
            _arcThrowOnUpdate = a0;
            Assert.Throws<InvalidOperationException>(() => invokeUpdate(root));
            Assert.Equal(2, _disposes);

            // 5. OnFinished throws: TempList still recycled.
            _arcThrowOnUpdate = null;
            _arcFinishedSet = [a1];
            _throwOnArcFinished = true;
            Assert.Throws<InvalidOperationException>(() => invokeUpdate(root));
            Assert.Equal(3, _disposes);
        }
        finally
        {
            _arcFinishedSet = null;
            _arcThrowOnUpdate = null;
            _finishedArcs = null;
            _throwOnArcFinished = false;
            patch.UnpatchAll(TestId + ".arc");
            spy.UnpatchAll(TestId + ".arc.spy");
        }
    }

    [Fact]
    public void SimNuggetUpdateRecyclesTempHashSetOnEarlyReturnNormalAndThrow()
    {
        var patch = new Harmony(TestId + ".nugget");
        var spy = new Harmony(TestId + ".nugget.spy");
        using IDisposable poolSpy = CountRecycles<TempHashSet<Nugget>>(static () => TempHashSet<Nugget>.Alloc().Dispose());
        try
        {
            MethodInfo getRadar = AccessTools.Method(typeof(SimShipsManager), nameof(SimShipsManager.GetRadarCirclesForTeam), [typeof(int), typeof(bool)]);
            MethodInfo addDotBatch = AccessTools.Method(typeof(SimNuggetManager), "AddToNuggetDotBatch", [typeof(SimNuggetManager.INuggetDotInfo), typeof(IntVector2)]);
            foreach (MethodInfo stub in new[] { getRadar, addDotBatch })
            {
                Assert.True(Patcher.TryDisableInlining(stub, out string? err), err);
            }

            spy.Patch(getRadar, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(GetRadarCirclesStub)));
            spy.Patch(addDotBatch, prefix: new HarmonyMethod(typeof(NonSimUpdateAllocTests), nameof(AddToNuggetDotBatchStub)));
            patch.Patch(NonSimUpdateAlloc.SimNuggetUpdate,
                transpiler: new HarmonyMethod(typeof(NonSimUpdateAlloc), nameof(NonSimUpdateAlloc.Transpiler)));

            var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
            AccessTools.Field(typeof(SceneRoot), "<FixedUpdater>k__BackingField").SetValue(sim, new FixedUpdater(1f / 30f));
            AccessTools.Field(typeof(SceneRoot), "<Clock>k__BackingField").SetValue(sim, new Clock());
            AccessTools.Field(typeof(SimRoot), "<Ships>k__BackingField")
                .SetValue(sim, RuntimeHelpers.GetUninitializedObject(typeof(SimShipsManager)));
            AccessTools.Field(typeof(SimRoot), "<Mode>k__BackingField")
                .SetValue(sim, RuntimeHelpers.GetUninitializedObject(typeof(SimModeManager)));

            var mgr = (SimNuggetManager)RuntimeHelpers.GetUninitializedObject(typeof(SimNuggetManager));
            AccessTools.Field(typeof(SimComponent), "<Sim>k__BackingField").SetValue(mgr, sim);
            var addableTree = new GeoTree<Nugget, Vector2>();
            var addableKeys = new Dictionary<Nugget, int>();
            AccessTools.Field(typeof(SimNuggetManager), "_dynamicNuggets").SetValue(mgr, new List<Nugget>());
            AccessTools.Field(typeof(SimNuggetManager), "_addableDotsTree").SetValue(mgr, addableTree);
            AccessTools.Field(typeof(SimNuggetManager), "_addableDotsTreeKeys").SetValue(mgr, addableKeys);

            var invokeUpdate = (Action<SceneRoot>)Delegate.CreateDelegate(
                typeof(Action<SceneRoot>), mgr, NonSimUpdateAlloc.SimNuggetUpdate);

            // 1. IsUsingDots == false: early return BEFORE TempHashSet.Alloc (0 recycles).
            _disposes = 0;
            _radarCircles = [];
            _throwInRadarCircles = false;
            _throwInAddDotBatch = false;
            _addedDotNuggets = [];
            mgr.IsUsingDots = false;
            invokeUpdate(sim);
            Assert.Equal(0, _disposes);

            // 2. IsUsingDots == true, no nuggets found (Count <= 0 early return): still recycles TempHashSet.
            mgr.IsUsingDots = true;
            invokeUpdate(sim);
            Assert.Equal(1, _disposes);

            // 3. Normal path with 2 unscanned nuggets: scans, removes from tree, adds in UniqueID order, and recycles.
            Nugget n20 = MakeNugget(20u);
            Nugget n10 = MakeNugget(10u);
            addableKeys[n20] = addableTree.AddGetKey(n20, new Vector2(1f, 2f));
            addableKeys[n10] = addableTree.AddGetKey(n10, new Vector2(2f, 1f));
            _radarCircles = [new SightCircle(new Circle(0f, 0f, 100f), null, new object(), Time.Zero)];
            invokeUpdate(sim);
            Assert.Equal(2, _disposes);
            Assert.Equal(new SimNuggetManager.INuggetDotInfo[] { n10, n20 }, _addedDotNuggets);
            Assert.True(((SimNuggetManager.INuggetDotInfo)n10).IsScanned);
            Assert.True(((SimNuggetManager.INuggetDotInfo)n20).IsScanned);
            Assert.Empty(addableKeys);
            Assert.Equal(0, addableTree.Count);

            // 4. Exception inside GetRadarCirclesForTeam: TempHashSet still recycled.
            _throwInRadarCircles = true;
            Assert.Throws<InvalidOperationException>(() => invokeUpdate(sim));
            Assert.Equal(3, _disposes);

            // 5. Exception inside AddToNuggetDotBatch: TempHashSet still recycled.
            _throwInRadarCircles = false;
            _throwInAddDotBatch = true;
            Nugget n30 = MakeNugget(30u);
            addableKeys[n30] = addableTree.AddGetKey(n30, new Vector2(3f, 3f));
            Assert.Throws<InvalidOperationException>(() => invokeUpdate(sim));
            Assert.Equal(4, _disposes);
        }
        finally
        {
            _radarCircles = null;
            _addedDotNuggets = null;
            _throwInRadarCircles = false;
            _throwInAddDotBatch = false;
            patch.UnpatchAll(TestId + ".nugget");
            spy.UnpatchAll(TestId + ".nugget.spy");
        }
    }

    private static Nugget MakeNugget(uint id)
    {
        var nugget = (Nugget)RuntimeHelpers.GetUninitializedObject(typeof(Nugget));
        AccessTools.Field(typeof(SimObject), "<UniqueID>k__BackingField").SetValue(nugget, default(ObjectID) + id);
        return nugget;
    }

    private sealed record FastParallelCall(
        int From,
        int To,
        FastParallelAction Body,
        object? Data,
        bool CopyStackData,
        int? BatchSize,
        string? ProfilerName);

    [ThreadStatic] private static int _disposes;
    [ThreadStatic] private static bool _incompatible;
    [ThreadStatic] private static int _reboundCount;
    [ThreadStatic] private static int _fastParallelCount;
    [ThreadStatic] private static int _updateEffectCalls;
    [ThreadStatic] private static List<(object Effect, SceneRoot Root)>? _updatedEffects;
    private static bool _captureFastParallelArgs;
    private static FastParallelCall? _lastFastParallelArgs;
    private static bool _splitIntoSingleElementBatches;
    private static object? _throwOnEffect;
    private static ConcurrentDictionary<object, SceneRoot>? _concurrentRecorded;
    private static ConcurrentBag<object>? _concurrentStates;
    private static Barrier? _fastParallelBarrier;
    [ThreadStatic] private static HashSet<ArcShieldEffect>? _arcFinishedSet;
    [ThreadStatic] private static ArcShieldEffect? _arcThrowOnUpdate;
    [ThreadStatic] private static List<ArcShieldEffect>? _finishedArcs;
    [ThreadStatic] private static bool _throwOnArcFinished;
    [ThreadStatic] private static IReadOnlyList<SightCircle>? _radarCircles;
    [ThreadStatic] private static bool _throwInRadarCircles;
    [ThreadStatic] private static bool _throwInAddDotBatch;
    [ThreadStatic] private static List<SimNuggetManager.INuggetDotInfo>? _addedDotNuggets;

    private static IDisposable CountRecycles<T>(Action warmCctor) where T : class
    {
        warmCctor();
        Deinitializer<T>? prev = ObjectPool<T>.Deinitializer;
        ObjectPool<T>.Deinitializer = obj =>
        {
            _disposes++;
            prev?.Invoke(obj);
        };
        return new RestoreAction(() => ObjectPool<T>.Deinitializer = prev);
    }

    private sealed class RestoreAction(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    public static bool IncompatibleStub(ref bool __result)
    {
        __result = _incompatible;
        return false;
    }

    public static bool CountReBoundThreadSafe()
    {
        _reboundCount++;
        return false;
    }

    public static bool CountReBound()
    {
        _reboundCount++;
        return false;
    }

    public static bool RecordUpdateEffect(object __instance, SceneRoot root)
    {
        if (ReferenceEquals(__instance, _throwOnEffect))
        {
            throw new InvalidOperationException("effect update boom");
        }
        if (_concurrentRecorded != null)
        {
            _concurrentRecorded[__instance] = root;
            return false;
        }
        _updateEffectCalls++;
        _updatedEffects?.Add((__instance, root));
        return false;
    }

    public static bool SpyFastParallelFor(
        int fromInclusive,
        int toExclusive,
        FastParallelAction body,
        object? data,
        bool copyStackData,
        int? batchSize,
        string? profilerName)
    {
        if (!ReferenceEquals(body, NonSimUpdateAlloc.ShipBatchUpdateAction))
        {
            return true;
        }
        _fastParallelCount++;
        if (_captureFastParallelArgs)
        {
            _lastFastParallelArgs = new FastParallelCall(fromInclusive, toExclusive, body, data, copyStackData, batchSize, profilerName);
        }
        if (_fastParallelBarrier != null)
        {
            _concurrentStates?.Add(data!);
            if (!_fastParallelBarrier.SignalAndWait(5_000))
            {
                throw new TimeoutException("concurrent FastParallel.For barrier timed out");
            }
        }
        if (_splitIntoSingleElementBatches)
        {
            for (int i = fromInclusive; i < toExclusive; i++)
            {
                body(i, i + 1, data);
            }
        }
        else
        {
            body(fromInclusive, toExclusive, data);
        }
        return false;
    }

    public static bool ArcUpdateStub(ArcShieldEffect __instance, out bool finished)
    {
        if (ReferenceEquals(__instance, _arcThrowOnUpdate))
        {
            throw new InvalidOperationException("arc update boom");
        }
        finished = _arcFinishedSet?.Contains(__instance) == true;
        return false;
    }

    public static bool ArcOnFinishedStub(ArcShieldEffect __instance)
    {
        if (_throwOnArcFinished)
        {
            throw new InvalidOperationException("arc finished boom");
        }
        _finishedArcs?.Add(__instance);
        return false;
    }

    public static bool GetRadarCirclesStub(ref IReadOnlyList<SightCircle> __result)
    {
        if (_throwInRadarCircles)
        {
            throw new InvalidOperationException("radar boom");
        }
        __result = _radarCircles ?? Array.Empty<SightCircle>();
        return false;
    }

    public static bool AddToNuggetDotBatchStub(SimNuggetManager.INuggetDotInfo n)
    {
        if (_throwInAddDotBatch)
        {
            throw new InvalidOperationException("dot batch boom");
        }
        _addedDotNuggets?.Add(n);
        return false;
    }
}
