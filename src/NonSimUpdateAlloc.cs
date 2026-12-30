using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Cosmoteer.Resources;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.MediaEffects;
using Halfling.Geometry;
using Halfling.Geometry.Containers;
using Halfling.Geometry.Containers2D;
using Halfling.Performance;
using Halfling.Pooling;
using Halfling.Scene2D;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates three non-sim per-frame allocations and leaks (zero visual change, 100% lockstep MP-safe):
/// <list type="number">
/// <item><c>BaseShipQuadEffect&lt;ShipQuadPointStatic, ShipQuadPointDynamic&gt;.ShipPrimitiveBatch.Update</c>: keeps
/// vanilla <c>FastParallel.For</c> (preserving parallel execution and overlapping effect registration/blending order)
/// while replacing the per-batch closure + <c>FastParallelAction</c> delegate allocation with a static delegate and a
/// pooled state payload.</item>
/// <item><c>ArcShieldEffect.BatchedArcShieldRenderer.Update</c>: wraps the body in
/// <c>try / finally { tempList?.Dispose(); }</c> so the lazily allocated <c>TempList&lt;ArcShieldEffect&gt;</c> is
/// returned to its pool.</item>
/// <item><c>SimNuggetManager.Update</c>: preserves dynamic nugget interpolation, <c>!IsUsingDots</c> early return,
/// and deterministic radar refresh; bypasses the empty <c>GeoTree</c> scan when <c>_addableDotsTreeKeys.Count == 0</c>;
/// and eliminates per-frame <c>HashSet&lt;Nugget&gt;</c>, boxed <c>IReadOnlyList</c> enumerator, per-radar-circle
/// <c>Predicate&lt;Nugget&gt;</c> closure, and <c>OrderBy</c> allocations via pooled <c>TempHashSet</c>/<c>TempList</c>
/// while flushing discovered dots in exact <c>UniqueID</c> order.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_NONSIM_UPDATE_ALLOC=0</c>.
/// </summary>
internal static class NonSimUpdateAlloc
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_NONSIM_UPDATE_ALLOC"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string ShipPrimitiveBatchUpdateIlSha256 = "A1B4E8494AFF0E7D2F83885650B2D43CF1AE694AEE81E63386663940F87FB9D9";
    private const string ShipPrimitiveBatchUpdateEffectsIlSha256 = "B753FA0116D54779009C049AA32E933805D5F803EC1D3BEB32BEA8C936752E88";
    private const string BatchedArcShieldUpdateIlSha256 = "7B22ED8DF056CACAD3C76AEB05EFED9201F5C553CC9061A9C60F8C0401FA1C4F";
    private const string SimNuggetUpdateIlSha256 = "B70F3D56ACE6F8332C2B2442228396FC0D52E7C342B5D53592EF125FA4070802";
    private const string SimNuggetDetFindAddableDotsIlSha256 = "BB3129A8AFC5C64DFC018F029FF8F3DF866176E8D7F8974A2F47D76FB741F814";
    private const string SimNuggetDotPredicateIlSha256 = "84FF5FA7A19645B4488F8065E8A41F217D3E61B4350CB8FC1DFD3F7C16E3E2BA";

    internal static readonly MethodInfo ShipPrimitiveBatchUpdate = Require(
        typeof(BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.ShipPrimitiveBatch), "Update");
    internal static readonly MethodInfo BatchedArcShieldUpdate = Require(
        typeof(ArcShieldEffect.BatchedArcShieldRenderer), "Update");
    internal static readonly MethodInfo SimNuggetUpdate = Require(
        typeof(SimNuggetManager), "Update");

    internal static readonly (MethodInfo Target, string IlSha256)[] Targets =
    [
        (ShipPrimitiveBatchUpdate, ShipPrimitiveBatchUpdateIlSha256),
        (BatchedArcShieldUpdate, BatchedArcShieldUpdateIlSha256),
        (SimNuggetUpdate, SimNuggetUpdateIlSha256),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? Targets.Select(t => ((MethodBase)t.Target, typeof(NonSimUpdateAlloc))).ToArray()
        : [];

    private static MethodInfo Require(Type type, string name) =>
        type.GetMethod(name, All) ?? throw new MissingMethodException(type.FullName, name);

    private static MethodInfo DisposeOf(CodeInstruction allocCall)
    {
        if (allocCall.operand is not MethodInfo { Name: "Alloc" } alloc)
        {
            throw new InvalidOperationException("expected Temp*.Alloc call, got " + allocCall);
        }
        return AccessTools.Method(alloc.ReturnType, nameof(IDisposable.Dispose))
            ?? throw new MissingMethodException(alloc.ReturnType.FullName, nameof(IDisposable.Dispose));
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        (MethodInfo target, string sha) = Targets.Single(t => t.Target == original);
        List<CodeInstruction> code = Patcher.RequireIl(instructions, sha, target.DeclaringType!.Name + "." + target.Name);

        if (target == ShipPrimitiveBatchUpdate)
        {
            return ReplaceShipPrimitiveBatchUpdate(code);
        }
        if (target == BatchedArcShieldUpdate)
        {
            return WrapBatchedArcShieldUpdate(code, generator);
        }
        if (target == SimNuggetUpdate)
        {
            return WrapSimNuggetUpdate(code);
        }

        throw new InvalidOperationException("unexpected NonSimUpdateAlloc target: " + target);
    }

    /// <summary>Pins <c>_UpdateEffects</c> as well and routes <c>ShipPrimitiveBatch.Update</c> through the pooled-payload <c>FastParallel.For</c> helper.</summary>
    private static List<CodeInstruction> ReplaceShipPrimitiveBatchUpdate(List<CodeInstruction> code)
    {
        if (code[23].operand is not MethodInfo updateEffects)
        {
            throw new InvalidOperationException("ShipPrimitiveBatch.Update: missing _UpdateEffects method operand");
        }
        _ = Patcher.RequireIl(
            PatchProcessor.GetOriginalInstructions(updateEffects),
            ShipPrimitiveBatchUpdateEffectsIlSha256,
            "ShipPrimitiveBatch._UpdateEffects");
        return
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NonSimUpdateAlloc), nameof(UpdateShipPrimitiveBatch))),
            new CodeInstruction(OpCodes.Ret),
        ];
    }

    internal sealed class ShipBatchUpdateState
    {
        public BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.ShipPrimitiveBatch? Batch;
        public SceneRoot? Root;
    }

    private static readonly ConcurrentBag<ShipBatchUpdateState> ShipBatchStatePool = new();
    internal static readonly FastParallelAction ShipBatchUpdateAction = UpdateShipBatchRange;

    private static void UpdateShipBatchRange(int from, int to, object? data)
    {
        var state = (ShipBatchUpdateState)data!;
        var handles = state.Batch!._handles;
        SceneRoot root = state.Root!;
        for (int i = from; i < to; i++)
        {
            handles[i].Effect.UpdateEffect(root);
        }
    }

    /// <summary>Zero-alloc replacement for <c>ShipPrimitiveBatch.Update</c> preserving vanilla <c>FastParallel.For</c>.</summary>
    internal static void UpdateShipPrimitiveBatch(
        BaseShipQuadEffect<ShipQuadPointStatic, ShipQuadPointDynamic>.ShipPrimitiveBatch batch,
        SceneRoot root)
    {
        if (batch.Rules.IsIncompatibleWithSettings(batch.Ship!.Sim!))
        {
            return;
        }
        batch.SetNeedsReBoundThreadSafe();
        if (!ShipBatchStatePool.TryTake(out ShipBatchUpdateState? state))
        {
            state = new ShipBatchUpdateState();
        }
        state.Batch = batch;
        state.Root = root;
        try
        {
            Update(batch._handles.Count, state);
        }
        finally
        {
            state.Batch = null;
            state.Root = null;
            ShipBatchStatePool.Add(state);
        }
    }

    private static void Update(int count, ShipBatchUpdateState state) =>
        FastParallel.For(0, count, ShipBatchUpdateAction, state, copyStackData: false, batchSize: null);

    /// <summary>
    /// Wraps <c>BatchedArcShieldRenderer.Update</c> after <c>tempList = null</c> in
    /// <c>try { vanilla body } finally { tempList?.Dispose(); }</c>.
    /// </summary>
    private static List<CodeInstruction> WrapBatchedArcShieldUpdate(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape: [0] ldnull, [1] stloc.0, [2] ldc.i4.0 ..., [17] call TempList<ArcShieldEffect>.Alloc, [18] stloc.0,
        // ..., [55] ret [L:done].
        if (code[0].opcode != OpCodes.Ldnull || code[1].opcode != OpCodes.Stloc_0)
        {
            throw new InvalidOperationException("BatchedArcShieldRenderer.Update: unexpected tempList initialization");
        }
        MethodInfo dispose = DisposeOf(code[17]);
        CodeInstruction ret = code[^1];
        if (ret.opcode != OpCodes.Ret)
        {
            throw new InvalidOperationException("BatchedArcShieldRenderer.Update: expected trailing ret");
        }

        code[2].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        Label end = generator.DefineLabel();
        Label skipDispose = generator.DefineLabel();
        code[^1] = new CodeInstruction(OpCodes.Leave, end).MoveLabelsFrom(ret);
        code.AddRange(
        [
            new CodeInstruction(OpCodes.Ldloc_0).WithBlocks(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)),
            new CodeInstruction(OpCodes.Brfalse_S, skipDispose),
            new CodeInstruction(OpCodes.Ldloc_0),
            new CodeInstruction(OpCodes.Callvirt, dispose),
            new CodeInstruction(OpCodes.Endfinally).WithLabels(skipDispose).WithBlocks(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)),
            new CodeInstruction(OpCodes.Ret).WithLabels(end),
        ]);
        return code;
    }

    /// <summary>
    /// Preserves the vanilla dynamic nugget interpolation loop and <c>!IsUsingDots</c> early return (<c>[0..32]</c>),
    /// pins <c>DetFindAddableDotsIntersectingWith</c> and the dot visibility predicate, and routes the dot-scan tail
    /// through <see cref="ScanAddableDots"/>.
    /// </summary>
    private static List<CodeInstruction> WrapSimNuggetUpdate(List<CodeInstruction> code)
    {
        // Pinned shape: [0..29] dynamic nugget UpdateDynamic loop, [30..32] if (!IsUsingDots) return;
        // [32] brfalse earlyRet, [33] newobj HashSet<Nugget>..ctor, ..., [124] ret [L:earlyRet,emptyRet,loopDone].
        if (code[32].operand is not Label earlyRet
            || code[33].opcode != OpCodes.Newobj
            || code[^1].opcode != OpCodes.Ret
            || !code[^1].labels.Contains(earlyRet))
        {
            throw new InvalidOperationException("SimNuggetManager.Update: unexpected IL shape");
        }

        MethodInfo detFind = code
            .Select(ci => ci.operand as MethodInfo)
            .SingleOrDefault(m => m is { Name: "DetFindAddableDotsIntersectingWith" })
            ?? throw new InvalidOperationException("SimNuggetManager.Update: missing DetFindAddableDotsIntersectingWith call");
        MethodInfo predicate = code
            .Where(ci => ci.opcode == OpCodes.Ldftn)
            .Select(ci => ci.operand as MethodInfo)
            .SingleOrDefault(m => m is { DeclaringType: { } dt } && dt.Name.Contains("DisplayClass", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("SimNuggetManager.Update: missing dot predicate ldftn");
        _ = Patcher.RequireIl(
            PatchProcessor.GetOriginalInstructions(detFind),
            SimNuggetDetFindAddableDotsIlSha256,
            "SimNuggetManager.DetFindAddableDotsIntersectingWith");
        _ = Patcher.RequireIl(
            PatchProcessor.GetOriginalInstructions(predicate),
            SimNuggetDotPredicateIlSha256,
            "SimNuggetManager.Update.DotPredicate");

        List<CodeInstruction> result = code.GetRange(0, 33);
        result.Add(new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[33]));
        result.Add(new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(NonSimUpdateAlloc), nameof(ScanAddableDots))));
        result.Add(new CodeInstruction(OpCodes.Ret).WithLabels(earlyRet));
        return result;
    }

    private sealed class NuggetUniqueIdComparer : IComparer<Nugget>
    {
        public static readonly NuggetUniqueIdComparer Instance = new();
        public int Compare(Nugget? x, Nugget? y) => x!.UniqueID.CompareTo(y!.UniqueID);
    }

    /// <summary>
    /// Zero-alloc replacement for the <c>SimNuggetManager.Update</c> dot-scan tail (after <c>IsUsingDots</c>):
    /// always refreshes deterministic radar circles, bypasses the <c>GeoTree</c> scan when no unscanned nuggets exist,
    /// inlines the hidden-sight filter to avoid per-circle closure allocations, and flushes discovered nuggets in exact
    /// ascending <c>UniqueID</c> order.
    /// </summary>
    internal static void ScanAddableDots(SimNuggetManager mgr)
    {
        // Always refresh deterministic radar circles first so cache side effects match vanilla even when no unscanned nuggets exist.
        IReadOnlyList<SightCircle> radarCircles = mgr.Sim.Ships.GetRadarCirclesForTeam(mgr.DotTeam, deterministic: true);
        if (mgr._addableDotsTreeKeys.Count == 0 || radarCircles.Count == 0)
        {
            return;
        }

        int dotTeam = mgr.DotTeam;
        GeoTree<Nugget, Vector2> tree = mgr._addableDotsTree;
        using TempHashSet<Nugget> found = TempHashSet<Nugget>.Alloc();
        using (TempList<Geo<Nugget, Vector2>> hits = TempList<Geo<Nugget, Vector2>>.Alloc())
        {
            bool? teamSeesHidden = null;
            int circleCount = radarCircles.Count;
            for (int i = 0; i < circleCount; i++)
            {
                SightCircle radarCircle = radarCircles[i];
                hits.Clear();
                tree.FindIntersectsWith(radarCircle.Circle, hits);
                int? seesHidden = radarCircle.SeesHiddenIndex;
                int hitCount = hits.Count;
                for (int j = 0; j < hitCount; j++)
                {
                    Nugget nugget = hits[j].Object;
                    int? isHiddenToSight = nugget.IsHiddenToSight;
                    if (!isHiddenToSight.HasValue
                        || isHiddenToSight.GetValueOrDefault() == seesHidden
                        || (teamSeesHidden ??= mgr.Sim.Mode.TeamSeesHiddenObjects(dotTeam)))
                    {
                        found.Add(nugget);
                    }
                }
            }
        }

        if (found.Count <= 0)
        {
            return;
        }

        using TempList<Nugget> sorted = TempList<Nugget>.Alloc();
        foreach (Nugget n in found)
        {
            sorted.Add(n);
        }
        if (sorted.Count > 1)
        {
            sorted.Sort(NuggetUniqueIdComparer.Instance);
        }

        int sortedCount = sorted.Count;
        for (int i = 0; i < sortedCount; i++)
        {
            Nugget item = sorted[i];
            SimNuggetManager.INuggetDotInfo dotInfo = item;
            dotInfo.IsScanned = true;
            mgr._addableDotsTreeKeys.Remove(item, out int key);
            tree.Remove(key);
            mgr.AddToNuggetDotBatch(dotInfo, SimNuggetManager.GetDotsBatchCell(dotInfo.Location));
        }
    }
}
