using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Modes;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.HitEffects;
using Halfling.Pooling;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

/// <summary>Runs alone: temporarily spies on shared-generic <c>TempHashSet&lt;T&gt;.Dispose</c>.</summary>
[CollectionDefinition(nameof(PoolLeakFixesTests), DisableParallelization = true)]
public sealed class PoolLeakFixesSerial;

[Collection(nameof(PoolLeakFixesTests))]
public sealed class PoolLeakFixesTests
{
    private const string TestId = "morgott.unofficialpatch.tests.poolleakfixes";

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(PoolLeakFixes.IsRequested("0"));
        Assert.True(PoolLeakFixes.IsRequested(null));
        Assert.True(PoolLeakFixes.IsRequested("1"));
        Assert.Equal(6, PoolLeakFixes.Targets.Length);
        Assert.Equal(6, PoolLeakFixes.Patches.Length);
        Assert.All(PoolLeakFixes.Targets, t =>
        {
            Assert.False(SharedGenericRetarget.IsShared(t.Target));
            Assert.Empty(Patcher.FindR2RInliners(t.Target));
        });
    }

    [Fact]
    public void TranspilersMatchRealGameIlAndPreserveContainsLogic()
    {
        foreach ((MethodInfo target, _) in PoolLeakFixes.Targets)
        {
            List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(target);
            List<CodeInstruction> code = PoolLeakFixes.Transpiler(
                PatchProcessor.GetOriginalInstructions(target),
                target,
                new DynamicMethod("x", null, null).GetILGenerator()).ToList();

            int expectedDelta = target == PoolLeakFixes.TeamSightRefresh ? 5 : 4;
            Assert.Equal(original.Count + expectedDelta, code.Count);
            Assert.Contains(code, ci => ci.opcode == OpCodes.Callvirt && ci.operand is MethodInfo { Name: nameof(IDisposable.Dispose) } m
                && m.DeclaringType!.Name.StartsWith("Temp", StringComparison.Ordinal));

            // Critical Codex invariant: Contains-without-Add methods must keep Contains and NEVER gain an Add call.
            if (target == PoolLeakFixes.AreaApplyWithoutOverlap
                || target == PoolLeakFixes.GridApplyWithoutOverlap
                || target == PoolLeakFixes.GridGetCellsWithoutOverlap)
            {
                Assert.Contains(code, ci => ci.operand is MethodInfo { Name: "Contains" });
                Assert.DoesNotContain(code, ci => ci.operand is MethodInfo { Name: "Add", DeclaringType: { } dt } && dt.Name.Contains("HashSet", StringComparison.Ordinal));
            }
        }

        // OverlayUnderlays: early-return label (VelocityIndicatorDisplayMode != All) must stay on ret, outside try/finally.
        List<CodeInstruction> overlay = PoolLeakFixes.Transpiler(
            PatchProcessor.GetOriginalInstructions(PoolLeakFixes.OverlayUnderlays),
            PoolLeakFixes.OverlayUnderlays,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        var earlyRet = Assert.IsType<Label>(overlay[425].operand);
        Assert.Contains(earlyRet, overlay[^1].labels);
        Assert.Equal(OpCodes.Ret, overlay[^1].opcode);
    }

    [Fact]
    public void TranspilersRejectChangedIl()
    {
        foreach ((MethodInfo target, _) in PoolLeakFixes.Targets)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            Assert.Throws<InvalidOperationException>(() =>
                PoolLeakFixes.Transpiler(code, target, new DynamicMethod("x", null, null).GetILGenerator()).ToList());
        }
    }

    [Fact]
    public void AreaAndGridHashSetLeaksRecycleOnNormalExitAndThrow()
    {
        var patch = new Harmony(TestId + ".sets");
        using IDisposable spy = CountRecycles<TempHashSet<Part>>(static () => TempHashSet<Part>.Alloc().Dispose());

        try
        {
            var transpiler = new HarmonyMethod(typeof(PoolLeakFixes), nameof(PoolLeakFixes.Transpiler));
            patch.Patch(PoolLeakFixes.AreaApplyWithoutOverlap, transpiler: transpiler);
            patch.Patch(PoolLeakFixes.GridApplyWithoutOverlap, transpiler: transpiler);
            patch.Patch(PoolLeakFixes.GridGetCellsWithoutOverlap, transpiler: transpiler);

            // 1. AreaStatusApplicationEffectRules.<AffectParts>g___ApplyWithoutOverlap|13_1
            var area = (AreaStatusApplicationEffectRules)RuntimeHelpers.GetUninitializedObject(typeof(AreaStatusApplicationEffectRules));
            Type areaDataType = PoolLeakFixes.AreaApplyWithoutOverlap.GetParameters()[0].ParameterType.GetElementType()!;
            Type areaClosureType = PoolLeakFixes.AreaApplyWithoutOverlap.GetParameters()[1].ParameterType.GetElementType()!;
            Type affectedCellType = areaDataType.GetField("Cells")!.FieldType.GetGenericArguments()[0];
            object emptyCells = Array.CreateInstance(affectedCellType, 0);
            object areaData = Activator.CreateInstance(areaDataType)!;
            areaDataType.GetField("Cells")!.SetValue(areaData, emptyCells);
            object areaClosure = Activator.CreateInstance(areaClosureType)!;

            _disposes = 0;
            PoolLeakFixes.AreaApplyWithoutOverlap.Invoke(area, [areaData, areaClosure]);
            Assert.Equal(1, _disposes);

            areaDataType.GetField("Cells")!.SetValue(areaData, ThrowingEnumerable(affectedCellType));
            Assert.IsType<InvalidOperationException>(
                Assert.Throws<TargetInvocationException>(() => PoolLeakFixes.AreaApplyWithoutOverlap.Invoke(area, [areaData, areaClosure])).InnerException);
            Assert.Equal(2, _disposes);

            // 2. GridStatusApplicationEffectRules.<AffectParts>g___ApplyWithoutOverlap|27_1
            var grid = (GridStatusApplicationEffectRules)RuntimeHelpers.GetUninitializedObject(typeof(GridStatusApplicationEffectRules));
            Type gridValuesType = PoolLeakFixes.GridApplyWithoutOverlap.GetParameters()[0].ParameterType.GetElementType()!;
            Type gridClosure27Type = PoolLeakFixes.GridApplyWithoutOverlap.GetParameters()[1].ParameterType.GetElementType()!;
            object gridValues = Activator.CreateInstance(gridValuesType)!;
            object gridClosure27 = Activator.CreateInstance(gridClosure27Type)!;
            gridClosure27Type.GetField("cells")!.SetValue(gridClosure27, Array.Empty<GridSearch.FoundCell>());

            _disposes = 0;
            PoolLeakFixes.GridApplyWithoutOverlap.Invoke(grid, [gridValues, gridClosure27]);
            Assert.Equal(1, _disposes);

            gridClosure27Type.GetField("cells")!.SetValue(gridClosure27, ThrowingFoundCells());
            Assert.IsType<InvalidOperationException>(
                Assert.Throws<TargetInvocationException>(() => PoolLeakFixes.GridApplyWithoutOverlap.Invoke(grid, [gridValues, gridClosure27])).InnerException);
            Assert.Equal(2, _disposes);

            // 3. GridStatusApplicationEffectRules.<AffectPartsPooled>g___GetCellsWithoutOverlap|28_1 (non-void float return!)
            Type gridClosure28Type = PoolLeakFixes.GridGetCellsWithoutOverlap.GetParameters()[2].ParameterType.GetElementType()!;
            object gridClosure28 = Activator.CreateInstance(gridClosure28Type)!;
            gridClosure28Type.GetField("cells")!.SetValue(gridClosure28, Array.Empty<GridSearch.FoundCell>());

            _disposes = 0;
            object? ret = PoolLeakFixes.GridGetCellsWithoutOverlap.Invoke(grid, [gridValues, null, gridClosure28]);
            Assert.Equal(0f, Assert.IsType<float>(ret));
            Assert.Equal(1, _disposes);

            gridClosure28Type.GetField("cells")!.SetValue(gridClosure28, ThrowingFoundCells());
            Assert.IsType<InvalidOperationException>(
                Assert.Throws<TargetInvocationException>(() => PoolLeakFixes.GridGetCellsWithoutOverlap.Invoke(grid, [gridValues, null, gridClosure28])).InnerException);
            Assert.Equal(2, _disposes);
        }
        finally
        {
            patch.UnpatchAll(TestId + ".sets");
        }
    }

    [Fact]
    public void TeamSightRefreshRecyclesMarkedOnNormalExitAndThrowAndSkipsWhenUpToDate()
    {
        var patch = new Harmony(TestId + ".sight");
        var spy = new Harmony(TestId + ".sight.spy");
        using IDisposable poolSpy = CountRecycles<TempHashSet<object>>(static () => TempHashSet<object>.Alloc().Dispose());

        try
        {
            patch.Patch(PoolLeakFixes.TeamSightRefresh, transpiler: new HarmonyMethod(typeof(PoolLeakFixes), nameof(PoolLeakFixes.Transpiler)));

            var circles = new SimShipsManager.TeamSightCircles { RefreshNum = 1u };
            var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
            var mode = (SimModeManager)RuntimeHelpers.GetUninitializedObject(typeof(SimModeManager));
            AccessTools.Field(typeof(SimRoot), "<Mode>k__BackingField")?.SetValue(sim, mode);

            // Early return when RefreshNum == refreshBuster: must NOT allocate or dispose.
            _disposes = 0;
            circles.Refresh(0, sim, [], useRadar: false, refreshBuster: 1u, deterministic: true);
            Assert.Equal(0, _disposes);

            // Normal refresh with empty ship list: disposes marked once and updates RefreshNum.
            spy.Patch(AccessTools.Method(typeof(SimModeManager), nameof(SimModeManager.TeamHasUnlimitedSightRange)),
                prefix: new HarmonyMethod(typeof(PoolLeakFixesTests), nameof(FalseOrThrow)));
            spy.Patch(AccessTools.Method(typeof(SimModeManager), nameof(SimModeManager.GetCustomSightCircles)),
                prefix: new HarmonyMethod(typeof(PoolLeakFixesTests), nameof(SkipMethod)));
            _throwInSight = false;
            circles.Refresh(0, sim, [], useRadar: false, refreshBuster: 2u, deterministic: true);
            Assert.Equal(1, _disposes);
            Assert.Equal(2u, circles.RefreshNum);

            // Exception inside lock: marked is STILL disposed AND monitor lock is released.
            _throwInSight = true;
            Assert.Throws<InvalidOperationException>(() =>
                circles.Refresh(0, sim, [], useRadar: false, refreshBuster: 3u, deterministic: true));
            Assert.Equal(2, _disposes);
            Assert.False(Monitor.IsEntered(circles));
        }
        finally
        {
            _throwInSight = false;
            patch.UnpatchAll(TestId + ".sight");
            spy.UnpatchAll(TestId + ".sight.spy");
        }
    }

    [Fact]
    public void GridAffectCellsPooledRecyclesTempListOnThrow()
    {
        var patch = new Harmony(TestId + ".cells");
        var spy = new Harmony(TestId + ".cells.spy");
        Type pooledCellData = typeof(GridStatusApplicationEffectRules).GetNestedType("PooledCellData", BindingFlags.NonPublic | BindingFlags.Public)!;
        Type tempListType = typeof(TempList<>).MakeGenericType(pooledCellData);
        MethodInfo dispose = AccessTools.Method(tempListType, nameof(IDisposable.Dispose));
        Assert.True(Patcher.TryDisableInlining(dispose, out string? err), err);
        spy.Patch(dispose, prefix: new HarmonyMethod(typeof(PoolLeakFixesTests), nameof(CountDispose)));

        try
        {
            patch.Patch(PoolLeakFixes.GridAffectCellsPooled, transpiler: new HarmonyMethod(typeof(PoolLeakFixes), nameof(PoolLeakFixes.Transpiler)));

            var grid = (GridStatusApplicationEffectRules)RuntimeHelpers.GetUninitializedObject(typeof(GridStatusApplicationEffectRules));
            Type valuesType = PoolLeakFixes.GridAffectCellsPooled.GetParameters()[1].ParameterType.GetElementType()!;
            object values = Activator.CreateInstance(valuesType)!;

            // Ship is null -> ship.Statuses throws NullReferenceException right inside the new try block -> TempList must still dispose!
            _disposes = 0;
            Assert.IsType<NullReferenceException>(
                Assert.Throws<TargetInvocationException>(() =>
                    PoolLeakFixes.GridAffectCellsPooled.Invoke(grid, [null, values, Array.Empty<GridSearch.FoundCell>()])).InnerException);
            Assert.Equal(1, _disposes);
        }
        finally
        {
            patch.UnpatchAll(TestId + ".cells");
            spy.UnpatchAll(TestId + ".cells.spy");
        }
    }

    private static object ThrowingEnumerable(Type elementType) =>
        Activator.CreateInstance(typeof(ThrowingSeq<>).MakeGenericType(elementType))!;

    private static IEnumerable<GridSearch.FoundCell> ThrowingFoundCells() => new ThrowingSeq<GridSearch.FoundCell>();

    private sealed class ThrowingSeq<T> : IEnumerable<T>
    {
        public IEnumerator<T> GetEnumerator() => throw new InvalidOperationException("enumerator boom");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [ThreadStatic] private static int _disposes;
    [ThreadStatic] private static bool _throwInSight;

    /// <summary>
    /// Counts <c>ObjectPool&lt;T&gt;.Recycle</c> calls without Harmony-patching shared-generic <c>TempHashSet&lt;T&gt;.Dispose</c>
    /// (which would leave a concrete-type passthrough wrapper redirecting other <c>TempHashSet&lt;RefType&gt;</c> pools).
    /// </summary>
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

    public static bool CountDispose()
    {
        _disposes++;
        return true;
    }

    public static bool FalseOrThrow(ref bool __result)
    {
        if (_throwInSight) throw new InvalidOperationException("sight boom");
        __result = false;
        return false;
    }

    public static bool SkipMethod() => false;
}
