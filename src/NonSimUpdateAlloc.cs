using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Cosmoteer.Resources;
using Cosmoteer.Simulation.MediaEffects;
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
/// <item><c>SimNuggetManager.Update</c>: replaces the per-frame <c>new HashSet&lt;Nugget&gt;()</c> in fog-of-war dot
/// scanning with <c>TempHashSet&lt;Nugget&gt;.Alloc()</c> and <c>try / finally { tempSet.Dispose(); }</c>.</item>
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
            return WrapSimNuggetUpdate(code, generator);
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
            FastParallel.For(0, batch._handles.Count, ShipBatchUpdateAction, state, copyStackData: false, batchSize: null, profilerName: "Update");
        }
        finally
        {
            state.Batch = null;
            state.Root = null;
            ShipBatchStatePool.Add(state);
        }
    }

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
    /// Replaces <c>new HashSet&lt;Nugget&gt;()</c> with <c>TempHashSet&lt;Nugget&gt;.Alloc()</c> and wraps the dot-scan
    /// tail in <c>try / finally { tempSet.Dispose(); }</c>, keeping the <c>!IsUsingDots</c> early return outside the
    /// <c>try</c> block and routing both the <c>Count &lt;= 0</c> early return and the post-<c>OrderBy</c> exit through
    /// <c>finally</c>.
    /// </summary>
    private static List<CodeInstruction> WrapSimNuggetUpdate(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape: [32] brfalse earlyRet, [33] newobj HashSet<Nugget>..ctor, [34] stloc.3, [35] ldarg.0 ...,
        // [75] ble emptyRet, ..., [118] leave.s loopDone, [119..123] enumerator finally, [124] ret [L:earlyRet,emptyRet,loopDone].
        if (code[32].operand is not Label earlyRet
            || code[33].opcode != OpCodes.Newobj
            || code[34].opcode != OpCodes.Stloc_3
            || code[75].operand is not Label emptyRet
            || code[118].operand is not Label loopDone)
        {
            throw new InvalidOperationException("SimNuggetManager.Update: unexpected IL shape");
        }
        CodeInstruction ret = code[^1];
        if (ret.opcode != OpCodes.Ret
            || !ret.labels.Contains(earlyRet)
            || !ret.labels.Contains(emptyRet)
            || !ret.labels.Contains(loopDone))
        {
            throw new InvalidOperationException("SimNuggetManager.Update: unexpected ret labels");
        }

        MethodInfo alloc = AccessTools.Method(typeof(TempHashSet<Nugget>), nameof(TempHashSet<Nugget>.Alloc), Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(TempHashSet<Nugget>).FullName, nameof(TempHashSet<Nugget>.Alloc));
        MethodInfo dispose = AccessTools.Method(typeof(TempHashSet<Nugget>), nameof(IDisposable.Dispose))
            ?? throw new MissingMethodException(typeof(TempHashSet<Nugget>).FullName, nameof(IDisposable.Dispose));
        LocalBuilder tempSet = generator.DeclareLocal(typeof(TempHashSet<Nugget>));

        code[33] = new CodeInstruction(OpCodes.Call, alloc).MoveLabelsFrom(code[33]);
        code.InsertRange(34,
        [
            new CodeInstruction(OpCodes.Dup),
            new CodeInstruction(OpCodes.Stloc, tempSet),
        ]);
        // [36] is `stloc.3`; [37] is `ldarg.0` right after storing the pooled set.
        code[37].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));

        ret.labels.Remove(emptyRet);
        ret.labels.Remove(loopDone);
        Label end = generator.DefineLabel();
        ret.labels.Add(end);

        code.InsertRange(code.Count - 1,
        [
            new CodeInstruction(OpCodes.Leave, end).WithLabels(emptyRet, loopDone),
            new CodeInstruction(OpCodes.Ldloc, tempSet).WithBlocks(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)),
            new CodeInstruction(OpCodes.Callvirt, dispose),
            new CodeInstruction(OpCodes.Endfinally).WithBlocks(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)),
        ]);
        return code;
    }
}
