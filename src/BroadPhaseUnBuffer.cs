using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Halfling.Physics2D.Collision;
using Halfling.Physics2D.Dynamics;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// <c>DynamicTreeBroadPhase.UnBufferMove(int proxyId)</c> linearly scans <c>_moveBuffer[0.._moveCount]</c> setting every
/// matching slot to <c>NullProxy (-1)</c>, while <c>BufferMove</c> appends duplicate proxy IDs on every move
/// (<c>Body.Synchronize</c> during ship splits and TOI substeps). Removing many fixtures in a step makes
/// <c>UnBufferMove</c> O(M) per fixture and leaves duplicate/tombstone entries for <c>UpdatePairs</c> to scan.
/// <para/>
/// Each <c>DynamicTreeBroadPhase&lt;BodyFixtureProxy&gt;</c> gets a per-instance <c>int[]</c> slot table in a
/// <see cref="ConditionalWeakTable{TKey, TValue}"/> mapping <c>proxyId -&gt; index in _moveBuffer</c> (<c>-1</c> when
/// absent). <see cref="BufferMove"/> deduplicates in O(1); <see cref="UnBufferMove"/> removes in O(1) via swap-with-last;
/// <see cref="ClearMoveBuffer"/> runs at vanilla's <c>_moveCount = 0</c> point (before <c>Array.Sort</c> and callbacks, so
/// callbacks that mutate the broad-phase are tracked for the next step) and resets only the <c>_moveCount</c> touched slots.
/// <para/>
/// Exact equivalence: <c>UpdatePairs</c> queries the tree (read-only) with <c>QueryCallback</c>, which appends
/// <c>(Min, Max)</c> pairs to <c>_pairBuffer</c>, then sorts <c>_pairBuffer</c> by the strict total order
/// <c>Pair.CompareTo</c> <c>(ProxyIdB, ProxyIdA)</c> and invokes the callback once per distinct pair. Neither the order nor
/// the multiplicity of entries in <c>_moveBuffer</c> can change the sorted unique pair sequence or callback order.
/// Transpiles the five public entry points (<c>AddProxy</c>, <c>RemoveProxy</c>, <c>MoveProxy</c>, <c>TouchProxy</c>,
/// <c>UpdatePairs</c>) directly so JIT inlining of private <c>BufferMove</c>/<c>UnBufferMove</c> cannot bypass the patch;
/// <c>BodyFixtureProxy</c> is a struct, so this instantiation is specialized (not shared generic).
/// Off: <c>UNOFFICIAL_PATCH_BROADPHASE_UNBUFFER=0</c>.
/// </summary>
internal static class BroadPhaseUnBuffer
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_BROADPHASE_UNBUFFER"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly Type BroadPhaseType = typeof(DynamicTreeBroadPhase<BodyFixtureProxy>);

    private static MethodInfo RequireMethod(string name) =>
        BroadPhaseType.GetMethod(name, DeclaredInstance)
        ?? throw new MissingMethodException(BroadPhaseType.FullName, name);

    private static readonly FieldInfo MoveCountField = BroadPhaseType.GetField("_moveCount", DeclaredInstance)
        ?? throw new MissingFieldException(BroadPhaseType.FullName, "_moveCount");

    private static readonly MethodInfo NativeBufferMove = RequireMethod("BufferMove");
    private static readonly MethodInfo NativeUnBufferMove = RequireMethod("UnBufferMove");
    private static readonly MethodInfo NativeQueryCallback = RequireMethod("QueryCallback");

    private const string NativeBufferMoveSha256 = "78302B3D81F83995391658182C2D0624A5BA3457043F5D4EB692144174323AE2";
    private const string NativeUnBufferMoveSha256 = "3E772F689CD4F89957454F1D1BFC610320D5AADF2A19975943C0492DA4AB375E";
    private const string NativeQueryCallbackSha256 = "6F9E791E733476A69F6A697F35A9D65EF3BF5004A4360DC1E0B326BB24C71F46";

    private enum RewriteKind
    {
        BufferMove,
        UnBufferMove,
        ClearMoveBuffer,
    }

    private static readonly (MethodInfo Target, string Sha256, RewriteKind Kind)[] Methods =
    [
        (RequireMethod(nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.AddProxy)), "95081F3D06FBDC8BFBAF4278B06BE4715AE8CEF4045E100A19725CD9D1437B21", RewriteKind.BufferMove),
        (RequireMethod(nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.RemoveProxy)), "9250B1097EF7CF54F15381F162C3824BA1B056A2C352D695975F83F3775520C6", RewriteKind.UnBufferMove),
        (RequireMethod(nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.MoveProxy)), "10A4F850D5E653660DC18F5A0714C41493BA0184733D9CDDF6D79987028F3DFF", RewriteKind.BufferMove),
        (RequireMethod(nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.TouchProxy)), "42E94249C71B4CD2418FC2B016948AD5BBAFF169F84A780F61A9436DCF9779CB", RewriteKind.BufferMove),
        (RequireMethod(nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.UpdatePairs)), "47B9D08185D4BEE20D5AB525921774BB47CC0016E964CABEA732723BC09819A6", RewriteKind.ClearMoveBuffer),
    ];

    internal static readonly MethodInfo[] Targets = Methods.Select(m => m.Target).ToArray();

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? Targets.Select(t => ((MethodBase)t, typeof(BroadPhaseUnBuffer))).ToArray()
        : [];

    private static readonly MethodInfo BufferMoveReplacement = AccessTools.Method(typeof(BroadPhaseUnBuffer), nameof(BufferMove))
        ?? throw new MissingMethodException(nameof(BroadPhaseUnBuffer), nameof(BufferMove));
    private static readonly MethodInfo UnBufferMoveReplacement = AccessTools.Method(typeof(BroadPhaseUnBuffer), nameof(UnBufferMove))
        ?? throw new MissingMethodException(nameof(BroadPhaseUnBuffer), nameof(UnBufferMove));
    private static readonly MethodInfo ClearMoveBufferReplacement = AccessTools.Method(typeof(BroadPhaseUnBuffer), nameof(ClearMoveBuffer))
        ?? throw new MissingMethodException(nameof(BroadPhaseUnBuffer), nameof(ClearMoveBuffer));

    internal static void ValidateNative()
    {
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(NativeBufferMove), NativeBufferMoveSha256, "DynamicTreeBroadPhase.BufferMove");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(NativeUnBufferMove), NativeUnBufferMoveSha256, "DynamicTreeBroadPhase.UnBufferMove");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(NativeQueryCallback), NativeQueryCallbackSha256, "DynamicTreeBroadPhase.QueryCallback");
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        ValidateNative();
        (MethodInfo target, string sha256, RewriteKind kind) = Methods.Single(m => m.Target == original);
        string name = "DynamicTreeBroadPhase." + target.Name;
        List<CodeInstruction> code = Patcher.RequireIl(instructions, sha256, name);
        if (kind == RewriteKind.ClearMoveBuffer)
        {
            int stores = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (!code[i].StoresField(MoveCountField)) continue;
                if (i < 2 || code[i - 2].opcode != OpCodes.Ldarg_0 || code[i - 1].opcode != OpCodes.Ldc_I4_0
                    || code[i - 1].labels.Count != 0 || code[i - 1].blocks.Count != 0
                    || code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                {
                    throw new InvalidOperationException($"{name}: unexpected _moveCount reset sequence");
                }
                code[i - 1].opcode = OpCodes.Nop;
                code[i - 1].operand = null;
                code[i].opcode = OpCodes.Call;
                code[i].operand = ClearMoveBufferReplacement;
                stores++;
            }
            if (stores != 1) throw new InvalidOperationException($"{name}: {stores} _moveCount stores, expected 1");
            return code;
        }

        MethodInfo native = kind == RewriteKind.BufferMove ? NativeBufferMove : NativeUnBufferMove;
        MethodInfo replacement = kind == RewriteKind.BufferMove ? BufferMoveReplacement : UnBufferMoveReplacement;
        int sites = 0;
        foreach (CodeInstruction ci in code)
        {
            if (!ci.Calls(native)) continue;
            ci.opcode = OpCodes.Call;
            ci.operand = replacement;
            sites++;
        }
        if (sites != 1) throw new InvalidOperationException($"{name}: {sites} {native.Name} calls, expected 1");
        return code;
    }

    private sealed class MoveIndex
    {
        internal int[] Slot;

        internal MoveIndex(int capacity)
        {
            Slot = new int[capacity];
            Array.Fill(Slot, -1);
        }

        internal void EnsureCapacity(int proxyId)
        {
            if (proxyId < Slot.Length) return;
            int oldLen = Slot.Length;
            int newLen = (int)Math.Min(Array.MaxLength, Math.Max((long)proxyId + 1, (long)oldLen * 2));
            int[] next = new int[newLen];
            Array.Copy(Slot, next, oldLen);
            Array.Fill(next, -1, oldLen, newLen - oldLen);
            Slot = next;
        }
    }

    private static readonly ConditionalWeakTable<DynamicTreeBroadPhase<BodyFixtureProxy>, MoveIndex> Indices = new();
    private static readonly ConditionalWeakTable<DynamicTreeBroadPhase<BodyFixtureProxy>, MoveIndex>.CreateValueCallback CreateIndexCallback = CreateIndex;

    internal static void Disable() => Indices.Clear();

    private static MoveIndex GetOrCreateIndex(DynamicTreeBroadPhase<BodyFixtureProxy> bp) =>
        Indices.TryGetValue(bp, out MoveIndex? index) ? index : Indices.GetValue(bp, CreateIndexCallback);

    /// <summary>
    /// Creates an index for <paramref name="bp"/>, compacting and deduplicating any entries already buffered before the
    /// patch attached so the bijection between <c>_moveBuffer[0.._moveCount]</c> and <c>Slot</c> holds from the first call.
    /// </summary>
    private static MoveIndex CreateIndex(DynamicTreeBroadPhase<BodyFixtureProxy> bp)
    {
        int count = bp._moveCount;
        int[] buf = bp._moveBuffer;
        int maxProxy = 15;
        for (int i = 0; i < count; i++)
        {
            int p = buf[i];
            if (p > maxProxy) maxProxy = p;
        }
        var index = new MoveIndex(maxProxy + 1);
        if (count == 0) return index;
        int[] slot = index.Slot;
        int write = 0;
        for (int i = 0; i < count; i++)
        {
            int p = buf[i];
            if (p < 0 || slot[p] >= 0) continue;
            buf[write] = p;
            slot[p] = write++;
        }
        bp._moveCount = write;
        return index;
    }

    /// <summary>O(1) deduplicating replacement for <c>DynamicTreeBroadPhase.BufferMove</c>.</summary>
    internal static void BufferMove(DynamicTreeBroadPhase<BodyFixtureProxy> bp, int proxyId)
    {
        if (proxyId < 0) return; // NullProxy (-1) is ignored by UpdatePairs
        MoveIndex index = GetOrCreateIndex(bp);
        if (proxyId >= index.Slot.Length) index.EnsureCapacity(proxyId);
        int[] slot = index.Slot;
        if (slot[proxyId] >= 0) return;
        int count = bp._moveCount;
        if (count == bp._moveCapacity)
        {
            int[] oldBuffer = bp._moveBuffer;
            int newCapacity = bp._moveCapacity * 2;
            int[] newBuffer = new int[newCapacity];
            Array.Copy(oldBuffer, newBuffer, count);
            bp._moveCapacity = newCapacity;
            bp._moveBuffer = newBuffer;
        }
        bp._moveBuffer[count] = proxyId;
        bp._moveCount = count + 1;
        slot[proxyId] = count;
    }

    /// <summary>O(1) swap-with-last replacement for <c>DynamicTreeBroadPhase.UnBufferMove</c>.</summary>
    internal static void UnBufferMove(DynamicTreeBroadPhase<BodyFixtureProxy> bp, int proxyId)
    {
        if (proxyId < 0 || bp._moveCount == 0) return;
        MoveIndex index = GetOrCreateIndex(bp);
        int[] slot = index.Slot;
        if (proxyId >= slot.Length) return;
        int pos = slot[proxyId];
        if (pos < 0) return;
        slot[proxyId] = -1;
        int last = bp._moveCount - 1;
        bp._moveCount = last;
        if (pos != last)
        {
            int[] buf = bp._moveBuffer;
            int moved = buf[last];
            buf[pos] = moved;
            slot[moved] = pos;
        }
    }

    /// <summary>Resets touched slot entries and <c>_moveCount = 0</c> at vanilla's exact clear point in <c>UpdatePairs</c>.</summary>
    internal static void ClearMoveBuffer(DynamicTreeBroadPhase<BodyFixtureProxy> bp)
    {
        int count = bp._moveCount;
        if (count == 0) return;
        if (Indices.TryGetValue(bp, out MoveIndex? index))
        {
            int[] buf = bp._moveBuffer;
            int[] slot = index.Slot;
            for (int i = 0; i < count; i++)
            {
                int p = buf[i];
                if ((uint)p < (uint)slot.Length) slot[p] = -1;
            }
        }
        bp._moveCount = 0;
    }
}
