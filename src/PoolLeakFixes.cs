using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.HitEffects;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Returns six pooled <c>TempList</c>/<c>TempHashSet</c> allocations that vanilla never disposes (so their pools run dry
/// and every call allocates fresh collections):
/// <list type="number">
/// <item><c>SimShipsManager.TeamSightCircles.Refresh</c>: <c>TempHashSet&lt;object&gt; marked</c>.</item>
/// <item><c>SimOverlayRenderer.DrawShipSelectionUnderlays</c>: <c>TempList&lt;Ship&gt; tempList</c>.</item>
/// <item><c>AreaStatusApplicationEffectRules.AffectParts._ApplyWithoutOverlap</c>: <c>TempHashSet&lt;Part&gt;</c>.</item>
/// <item><c>GridStatusApplicationEffectRules.AffectCellsPooled</c>: <c>TempList&lt;PooledCellData&gt;</c>.</item>
/// <item><c>GridStatusApplicationEffectRules.AffectParts._ApplyWithoutOverlap</c>: <c>TempHashSet&lt;Part&gt;</c>.</item>
/// <item><c>GridStatusApplicationEffectRules.AffectPartsPooled._GetCellsWithoutOverlap</c>: <c>TempHashSet&lt;Part&gt;</c>.</item>
/// </list>
/// Each vanilla body stays completely intact (including vanilla <c>Contains</c>-without-<c>Add</c> behavior) and is only
/// wrapped in <c>try / finally { temp.Dispose(); }</c> so gameplay and RNG are bit-identical.
/// Off: <c>UNOFFICIAL_PATCH_POOL_LEAK_FIXES=0</c>.
/// </summary>
internal static class PoolLeakFixes
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_POOL_LEAK_FIXES"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    internal static readonly MethodInfo TeamSightRefresh = Require(typeof(SimShipsManager.TeamSightCircles), "Refresh");
    internal static readonly MethodInfo OverlayUnderlays = Require(typeof(SimOverlayRenderer), "DrawShipSelectionUnderlays");
    internal static readonly MethodInfo AreaApplyWithoutOverlap = Require(typeof(AreaStatusApplicationEffectRules), "<AffectParts>g___ApplyWithoutOverlap|13_1");
    internal static readonly MethodInfo GridAffectCellsPooled = Require(typeof(GridStatusApplicationEffectRules), "AffectCellsPooled");
    internal static readonly MethodInfo GridApplyWithoutOverlap = Require(typeof(GridStatusApplicationEffectRules), "<AffectParts>g___ApplyWithoutOverlap|27_1");
    internal static readonly MethodInfo GridGetCellsWithoutOverlap = Require(typeof(GridStatusApplicationEffectRules), "<AffectPartsPooled>g___GetCellsWithoutOverlap|28_1");

    internal static readonly (MethodInfo Target, string IlSha256)[] Targets =
    [
        (TeamSightRefresh, "81E2483F86D5DC8B3BD2A9E0AFED9855D6C6B7769F15EE09ACFC636230BF6F84"),
        (OverlayUnderlays, "6A5FED4A2B5403045C7CAAA07C4C7D44ABF43F80B8277373013080BF0278B655"),
        (AreaApplyWithoutOverlap, "EF86E41232819A7DE99FFEF43D928F233FEC501528FA2F33ADB3E5C1F6C2D7B3"),
        (GridAffectCellsPooled, "E1D7950C7BDFBA6D39394171DD143585F3BDE99EBC3B848E9A40D2EA26BE4471"),
        (GridApplyWithoutOverlap, "CA8826AAB098722DF651F99B5FD87CCA6EC1E4A36544C273EF81AF36EF95D52C"),
        (GridGetCellsWithoutOverlap, "2B47C27053B8C30EAE265DF9C30514E2AF66939CD68AC7DABCE58AD21BC14D19"),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? Targets.Select(t => ((MethodBase)t.Target, typeof(PoolLeakFixes))).ToArray()
        : [];

    private static MethodInfo Require(Type type, string name) =>
        type.GetMethod(name, All) ?? throw new MissingMethodException(type.FullName, name);

    private static MethodInfo DisposeOf(CodeInstruction allocCall)
    {
        if (allocCall.operand is not MethodInfo { Name: "Alloc" } alloc)
            throw new InvalidOperationException("expected Temp*.Alloc call, got " + allocCall);
        return AccessTools.Method(alloc.ReturnType, nameof(IDisposable.Dispose))
            ?? throw new MissingMethodException(alloc.ReturnType.FullName, nameof(IDisposable.Dispose));
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        (MethodInfo target, string sha) = Targets.Single(t => t.Target == original);
        List<CodeInstruction> code = Patcher.RequireIl(instructions, sha, target.DeclaringType!.Name + "." + target.Name);

        if (target == TeamSightRefresh)
            return WrapTeamSightRefresh(code, generator);
        if (target == OverlayUnderlays)
            return WrapOverlayUnderlays(code, generator);
        if (target == AreaApplyWithoutOverlap)
            return WrapVoidTail(code, generator, allocIndex: 0, tryStart: 2, OpCodes.Ldloc_0);
        if (target == GridAffectCellsPooled)
            return WrapVoidTail(code, generator, allocIndex: 3, tryStart: 5, OpCodes.Ldloc_1);
        if (target == GridApplyWithoutOverlap)
            return WrapVoidTail(code, generator, allocIndex: 0, tryStart: 2, OpCodes.Ldloc_0);
        if (target == GridGetCellsWithoutOverlap)
            return WrapGetCellsWithoutOverlap(code, generator);

        throw new InvalidOperationException("unexpected PoolLeakFixes target: " + target);
    }

    /// <summary>
    /// Inside <c>lock (this)</c>: <c>marked = Alloc(); try { vanilla rest } finally { marked.Dispose(); }</c>
    /// before the outer lock's <c>leave</c> and <c>Monitor.Exit</c> finally.
    /// </summary>
    private static List<CodeInstruction> WrapTeamSightRefresh(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape: [17] ldloca.s (closure), [18] call TempHashSet<object>.Alloc, [19] stfld marked, [20] body...,
        // [340] leave.s retLabel, [341] ldloc.1 [BeginFinallyBlock (lock)].
        MethodInfo dispose = DisposeOf(code[18]);
        object closureLocal = code[17].operand ?? throw new InvalidOperationException("missing closure local");
        object markedField = code[19].operand ?? throw new InvalidOperationException("missing marked field");
        if (code[340].opcode != OpCodes.Leave_S || code[340].operand is not Label lockExit)
            throw new InvalidOperationException("TeamSightCircles.Refresh: unexpected lock leave instruction");

        code[20].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        Label afterMarked = generator.DefineLabel();
        code[340] = new CodeInstruction(OpCodes.Leave, afterMarked).MoveLabelsFrom(code[340]);
        code.InsertRange(341,
        [
            new CodeInstruction(OpCodes.Ldloca_S, closureLocal).WithBlocks(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)),
            new CodeInstruction(OpCodes.Ldfld, markedField),
            new CodeInstruction(OpCodes.Callvirt, dispose),
            new CodeInstruction(OpCodes.Endfinally).WithBlocks(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)),
            new CodeInstruction(OpCodes.Leave, lockExit).WithLabels(afterMarked),
        ]);
        return code;
    }

    /// <summary>
    /// Wraps only the post-early-return tail (<c>tempList = Alloc(); try { GetOnScreen + foreach } finally { tempList.Dispose(); }</c>),
    /// keeping the early-return branch (<c>VelocityIndicatorDisplayMode != All</c>) targeting <c>ret</c> directly.
    /// </summary>
    private static List<CodeInstruction> WrapOverlayUnderlays(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape: [425] brtrue earlyRet, [426] call TempList<Ship>.Alloc, [427] stloc.s 32, [428] ldarg.0...,
        // [489] leave.s loopDone, [490..493] enumerator finally, [494] ret [labels: earlyRet, loopDone].
        MethodInfo dispose = DisposeOf(code[426]);
        object listLocal = code[427].operand ?? throw new InvalidOperationException("missing tempList local");
        if (code[425].operand is not Label earlyRet || code[489].operand is not Label loopDone)
            throw new InvalidOperationException("DrawShipSelectionUnderlays: unexpected branch labels");
        CodeInstruction ret = code[^1];
        if (ret.opcode != OpCodes.Ret || !ret.labels.Contains(earlyRet) || !ret.labels.Contains(loopDone))
            throw new InvalidOperationException("DrawShipSelectionUnderlays: unexpected ret labels");

        code[428].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        ret.labels.Remove(loopDone);
        Label end = generator.DefineLabel();
        ret.labels.Add(end);

        code.InsertRange(code.Count - 1,
        [
            new CodeInstruction(OpCodes.Leave, end).WithLabels(loopDone),
            new CodeInstruction(OpCodes.Ldloc_S, listLocal).WithBlocks(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)),
            new CodeInstruction(OpCodes.Callvirt, dispose),
            new CodeInstruction(OpCodes.Endfinally).WithBlocks(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)),
        ]);
        return code;
    }

    /// <summary>Wraps a void method whose only exit is <c>code[^1] == ret</c>: <c>try { [tryStart..^1] } finally { loc.Dispose(); }</c>.</summary>
    private static List<CodeInstruction> WrapVoidTail(List<CodeInstruction> code, ILGenerator generator, int allocIndex, int tryStart, OpCode loadLocal)
    {
        MethodInfo dispose = DisposeOf(code[allocIndex]);
        CodeInstruction ret = code[^1];
        if (ret.opcode != OpCodes.Ret)
            throw new InvalidOperationException("expected trailing ret");

        code[tryStart].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        Label end = generator.DefineLabel();
        code[^1] = new CodeInstruction(OpCodes.Leave, end).MoveLabelsFrom(ret);
        code.AddRange(
        [
            new CodeInstruction(loadLocal).WithBlocks(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)),
            new CodeInstruction(OpCodes.Callvirt, dispose),
            new CodeInstruction(OpCodes.Endfinally).WithBlocks(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)),
            new CodeInstruction(OpCodes.Ret).WithLabels(end),
        ]);
        return code;
    }

    /// <summary>Wraps <c>_GetCellsWithoutOverlap</c>, keeping <c>ldloc.1; ret</c> after <c>finally { loc.0.Dispose(); }</c>.</summary>
    private static List<CodeInstruction> WrapGetCellsWithoutOverlap(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape: [0] call TempHashSet<Part>.Alloc, [1] stloc.0, [2] ldc.r4 0 ..., [56] ldloc.1 [L:loopDone], [57] ret.
        MethodInfo dispose = DisposeOf(code[0]);
        if (code[^2].opcode != OpCodes.Ldloc_1 || code[^1].opcode != OpCodes.Ret)
            throw new InvalidOperationException("_GetCellsWithoutOverlap: unexpected return sequence");

        code[2].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
        Label end = generator.DefineLabel();
        CodeInstruction leave = new CodeInstruction(OpCodes.Leave, end).MoveLabelsFrom(code[^2]);
        code[^2].labels.Add(end);

        code.InsertRange(code.Count - 2,
        [
            leave,
            new CodeInstruction(OpCodes.Ldloc_0).WithBlocks(new ExceptionBlock(ExceptionBlockType.BeginFinallyBlock)),
            new CodeInstruction(OpCodes.Callvirt, dispose),
            new CodeInstruction(OpCodes.Endfinally).WithBlocks(new ExceptionBlock(ExceptionBlockType.EndExceptionBlock)),
        ]);
        return code;
    }
}
