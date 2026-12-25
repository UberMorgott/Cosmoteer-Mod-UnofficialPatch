using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Data;
using Cosmoteer.Game;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Resources;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.UI;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Ships.Roles;
using Halfling.Collections;
using Halfling.Geometry;
using Halfling.Graphics;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates burst garbage allocations when ships split:
/// <list type="bullet">
/// <item><c>ShipMetadata.CullPartMetadata</c> and <c>PartStateDictionary.RemoveAll</c> discard the list returned by
/// <c>Algorithms.RemoveAll</c>; those sites use <see cref="RemoveAll{T}"/> with a pooled list per type and read
/// <c>ReversibleMultiDictionary._forward</c> directly to bypass its <c>yield return</c> enumerator.</item>
/// <item><c>ShipMetadata.CopyPartMetadataFrom</c> pre-sizes every target dictionary/set, copies
/// <c>PartStateDictionary</c> storage directly via <see cref="CopyPartStates{TKey,TState}"/> (vetted in
/// <see cref="BlueprintToggleUpdates.OwnWriters"/>; <c>ShipMetadataToggleWrite.Finalizer</c> still wraps
/// <c>CopyPartMetadataFrom</c>), and reads <c>ReversibleMultiDictionary._forward</c> and
/// <c>ReversibleDictionary._forward</c> directly without resize churn or <c>yield return</c> iterators.</item>
/// <item><c>RoleManager.CopyRolesFrom</c> and <c>Role.Clone</c> pre-size target lists/dictionaries and avoid boxing
/// <c>Dictionary.Enumerator</c> through <c>AddRange</c>.</item>
/// </list>
/// Exact contents, iteration order, exceptions and blueprint toggle notifications are preserved.
/// Off: <c>UNOFFICIAL_PATCH_SPLIT_ALLOC=0</c>.
/// </summary>
internal static class SplitAlloc
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_SPLIT_ALLOC"));
    internal static bool IsRequested(string? value) => value != "0";

    internal static readonly MethodInfo Cull = AccessTools.Method(typeof(ShipMetadata), nameof(ShipMetadata.CullPartMetadata))
        ?? throw new MissingMethodException(nameof(ShipMetadata), nameof(ShipMetadata.CullPartMetadata));

    /// <summary>Shared generic code (TKey is a struct over a reference type); the color instantiation has no RemoveAll caller.</summary>
    internal static readonly MethodInfo ToggleRemoveAll =
        AccessTools.Method(typeof(PartStateDictionary<(PartSaveData, ID<PartToggleGuiRules>), int>), "RemoveAll")
        ?? throw new MissingMethodException("PartStateDictionary", "RemoveAll");

    internal static readonly MethodInfo CopyMetadataTarget = AccessTools.Method(typeof(ShipMetadata), nameof(ShipMetadata.CopyPartMetadataFrom), [typeof(ShipMetadata)])
        ?? throw new MissingMethodException(nameof(ShipMetadata), nameof(ShipMetadata.CopyPartMetadataFrom));

    internal static readonly MethodInfo CopyRolesTarget = AccessTools.Method(typeof(RoleManager), nameof(RoleManager.CopyRolesFrom), [typeof(RoleManager)])
        ?? throw new MissingMethodException(nameof(RoleManager), nameof(RoleManager.CopyRolesFrom));

    internal static readonly MethodInfo CloneRoleTarget = AccessTools.Method(typeof(Role), nameof(Role.Clone), [typeof(int?)])
        ?? throw new MissingMethodException(nameof(Role), nameof(Role.Clone));

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const BindingFlags NestedDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string CopyMetadataIlSha256 = "2A3DF4E9954FE05E7F21B8553DDDA3938B3714D6AC272A7D7F5FA9A340175FA0";
    private const string CopyRolesIlSha256 = "51BA52E01F14407452FD3A045E4E13994826F0855AC8562F0D4E4C14C4036B65";
    private const string CloneRoleIlSha256 = "7340C991F434DCB76FDC8EF6E7602E20F782F63A5DD1EBE6DEEBC9A8405643E4";
    private const string PartStateSetIlSha256 = "D75952BB80FF5135D49F64263AF3D024FB59F39936B914EF0B77471B526FBCF3";
    private const string PartStateGetEnumeratorIlSha256 = "8E589207F0CEC7C7EFF4C37FFB2D9ED3094C0DA0E5D3C45455C266E04B748BA8";
    private const string PartStateMoveNextIlSha256 = "E0279DC7B66360374AB7B2E74A494E1FE521803A38E6AC8C2D8CAFC04FAC254D";
    private const string MultiDictAddIlSha256 = "ADBF3828B7D687785ADE34180EBE808FF005850269D9068CE2F703D2E9D28322";
    private const string MultiDictGetEnumeratorIlSha256 = "EAE7124A0B34BBD11E5ACA8A295F763025594B4DA1287AE2CFCA6103E62687BC";
    private const string MultiDictMoveNextIlSha256 = "E057B5CF17BF6D375D9EF9C52DB3B3593BE3ABD32A8C63CDD746CB2E9285B7ED";
    private const string MultiDictIfaceRemoveIlSha256 = "403BFD374F93A41C91A4A7EE29299CDC50CA9A71E5BD4FEF782FD01F162F3B14";
    private const string RevDictAddIlSha256 = "7C2E64339505E57E46D0C937FD99BE5C4EFC32C86ED22EAE4D22D3F3F37AC795";
    private const string RevDictGetEnumeratorIlSha256 = "366D5818A8A3F8108D96345ABAA8007051FD8B607C5699A53A04C78819618BA0";
    private const string VanillaRemoveAllIlSha256 = "307089FDD8CF259CC9E65D24333807819ED38BC9B2EEC6CDBCF2CFC0865D0396";
    private const string AddRangeIlSha256 = "197024DD0D3802292B0AEB14BE3095F7FFEAA6F7D748E7989B6558809927EE86";

    private static readonly (MethodInfo Target, string IlSha256, int Sites)[] RemoveAllTargets =
    [
        (Cull, "49B24667D3CA8EE136F5FE7E092FE07D5A45BA82942894DF4407F1CE07EEC7F5", 9),
        (ToggleRemoveAll, "3707CD33CBC6587655FB6D69F446C35E5C67F58C72C35452A5E09B2D529538AC", 2),
    ];

    internal static readonly MethodInfo VanillaRemoveAll = typeof(Algorithms).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(m => m.Name == nameof(Algorithms.RemoveAll) && m.IsGenericMethodDefinition && m.GetParameters() is [var c, var p]
            && c.ParameterType.IsGenericType && c.ParameterType.GetGenericTypeDefinition() == typeof(ICollection<>)
            && p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(Predicate<>));

    internal static readonly MethodInfo CloneRoleAddRange = typeof(ExtensionsICollection).GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Single(m => m.Name == nameof(ExtensionsICollection.AddRange) && m.IsGenericMethodDefinition)
        .MakeGenericMethod(typeof(KeyValuePair<PriorityKey, int>));

    private static readonly MethodInfo Replacement = AccessTools.Method(typeof(SplitAlloc), nameof(RemoveAll));

    private static MethodInfo FindGetEnumeratorMoveNext(Type closedGenericType)
    {
        Type stateMachineDef = closedGenericType.GetGenericTypeDefinition()
            .GetNestedTypes(NestedDeclared)
            .Single(t => t.Name.StartsWith("<GetEnumerator>d__", StringComparison.Ordinal));
        return stateMachineDef.MakeGenericType(closedGenericType.GetGenericArguments())
            .GetMethod("MoveNext", DeclaredAll)
            ?? throw new MissingMethodException(stateMachineDef.Name, "MoveNext");
    }

    private static class RemoveAllMethods<T>
    {
        internal static readonly MethodInfo Vanilla = VanillaRemoveAll.MakeGenericMethod(typeof(T));
    }

    private static class PartStateMethods<TKey, TState>
        where TKey : notnull
        where TState : struct, IEquatable<TState>
    {
        // Use string names so BlueprintToggleUpdates.ScanAssembly sees no IL token to PartStateDictionary.Set outside OwnWriters.
        internal static readonly MethodInfo Set = typeof(PartStateDictionary<TKey, TState>).GetMethod("Set", DeclaredAll)
            ?? throw new MissingMethodException(typeof(PartStateDictionary<TKey, TState>).Name, "Set");

        internal static readonly MethodInfo GetEnumerator = typeof(PartStateDictionary<TKey, TState>).GetMethod("GetEnumerator", DeclaredAll, Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(PartStateDictionary<TKey, TState>).Name, "GetEnumerator");

        internal static readonly MethodInfo MoveNext = FindGetEnumeratorMoveNext(typeof(PartStateDictionary<TKey, TState>));

        internal static readonly MethodBase[] Bypassed = [Set, GetEnumerator, MoveNext];
    }

    private static class MultiDictMethods<TKey, TValue>
        where TKey : notnull
    {
        internal static readonly MethodInfo Add = typeof(ReversibleMultiDictionary<TKey, TValue>).GetMethod("Add", DeclaredAll, [typeof(TKey), typeof(TValue)])
            ?? throw new MissingMethodException(typeof(ReversibleMultiDictionary<TKey, TValue>).Name, "Add");

        internal static readonly MethodInfo GetEnumerator = typeof(ReversibleMultiDictionary<TKey, TValue>).GetMethod("GetEnumerator", DeclaredAll, Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(ReversibleMultiDictionary<TKey, TValue>).Name, "GetEnumerator");

        internal static readonly MethodInfo MoveNext = FindGetEnumeratorMoveNext(typeof(ReversibleMultiDictionary<TKey, TValue>));

        internal static readonly MethodInfo InterfaceRemove = typeof(ReversibleMultiDictionary<TKey, TValue>)
            .GetInterfaceMap(typeof(ICollection<KeyValuePair<TKey, TValue>>)).TargetMethods
            .Single(m => m.Name.EndsWith(".Remove", StringComparison.Ordinal) || m.Name == "Remove");

        internal static readonly MethodBase[] CopyBypassed = [Add, GetEnumerator, MoveNext];
        internal static readonly MethodBase[] RemoveAllBypassed = [GetEnumerator, MoveNext, InterfaceRemove, RemoveAllMethods<KeyValuePair<TKey, TValue>>.Vanilla];
    }

    private static class RevDictMethods<TKey, TValue>
        where TKey : notnull
        where TValue : notnull
    {
        internal static readonly MethodInfo Add = typeof(ReversibleDictionary<TKey, TValue>).GetMethod("Add", DeclaredAll, [typeof(TKey), typeof(TValue)])
            ?? throw new MissingMethodException(typeof(ReversibleDictionary<TKey, TValue>).Name, "Add");

        internal static readonly MethodInfo GetEnumerator = typeof(ReversibleDictionary<TKey, TValue>).GetMethod("GetEnumerator", DeclaredAll, Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(ReversibleDictionary<TKey, TValue>).Name, "GetEnumerator");

        internal static readonly MethodBase[] Bypassed = [Add, GetEnumerator];
    }

    internal static void ValidateNative()
    {
        ValidateRemoveAllNative();
        ValidateCopyMetadataNative();
        ValidateCloneRoleNative();
    }

    private static void ValidateRemoveAllNative()
    {
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(RemoveAllMethods<KeyValuePair<PartSaveData, PartSaveData>>.Vanilla), VanillaRemoveAllIlSha256, "Algorithms.RemoveAll");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MultiDictMethods<PartSaveData, PartSaveData>.GetEnumerator), MultiDictGetEnumeratorIlSha256, "ReversibleMultiDictionary.GetEnumerator");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MultiDictMethods<PartSaveData, PartSaveData>.MoveNext), MultiDictMoveNextIlSha256, "ReversibleMultiDictionary.<GetEnumerator>.MoveNext");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MultiDictMethods<PartSaveData, PartSaveData>.InterfaceRemove), MultiDictIfaceRemoveIlSha256, "ReversibleMultiDictionary.ICollection.Remove");
    }

    private static void ValidateCopyMetadataNative()
    {
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(PartStateMethods<(PartSaveData, ID<PartToggleGuiRules>), int>.Set), PartStateSetIlSha256, "PartStateDictionary.Set");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(PartStateMethods<(PartSaveData, ID<PartToggleGuiRules>), int>.GetEnumerator), PartStateGetEnumeratorIlSha256, "PartStateDictionary.GetEnumerator");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(PartStateMethods<(PartSaveData, ID<PartToggleGuiRules>), int>.MoveNext), PartStateMoveNextIlSha256, "PartStateDictionary.<GetEnumerator>.MoveNext");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MultiDictMethods<PartSaveData, PartSaveData>.Add), MultiDictAddIlSha256, "ReversibleMultiDictionary.Add");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MultiDictMethods<PartSaveData, PartSaveData>.GetEnumerator), MultiDictGetEnumeratorIlSha256, "ReversibleMultiDictionary.GetEnumerator");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(MultiDictMethods<PartSaveData, PartSaveData>.MoveNext), MultiDictMoveNextIlSha256, "ReversibleMultiDictionary.<GetEnumerator>.MoveNext");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(RevDictMethods<(PartSaveData, ID<PartComponentRules>), PartSaveData>.Add), RevDictAddIlSha256, "ReversibleDictionary.Add");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(RevDictMethods<(PartSaveData, ID<PartComponentRules>), PartSaveData>.GetEnumerator), RevDictGetEnumeratorIlSha256, "ReversibleDictionary.GetEnumerator");
    }

    private static void ValidateCloneRoleNative() =>
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(CloneRoleAddRange), AddRangeIlSha256, "ExtensionsICollection.AddRange");

    internal static bool HasForeignPatches(MethodBase method)
    {
        Patches? patches = Harmony.GetPatchInfo(method);
        if (patches == null) return false;
        foreach (string owner in patches.Owners)
        {
            if (owner != Patcher.HarmonyId) return true;
        }
        return false;
    }

    internal static bool HasForeignPatches(MethodBase[] methods)
    {
        for (int i = 0; i < methods.Length; i++)
        {
            if (HasForeignPatches(methods[i])) return true;
        }
        return false;
    }

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? [
            (Cull, typeof(SplitAlloc)),
            (ToggleRemoveAll, typeof(SplitAlloc)),
            (CopyMetadataTarget, typeof(CopyMetadataHook)),
            (CopyRolesTarget, typeof(CopyRolesHook)),
            (CloneRoleTarget, typeof(CloneRoleHook)),
        ]
        : [];

    /// <summary>Each discarded <c>Algorithms.RemoveAll&lt;T&gt;(c, p); pop</c> becomes <c>SplitAlloc.RemoveAll&lt;T&gt;(c, p)</c>.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        ValidateRemoveAllNative();
        (MethodInfo target, string sha, int expected) = RemoveAllTargets.Single(t => t.Target.Name == original.Name);
        string name = target.DeclaringType!.Name + "." + target.Name;
        List<CodeInstruction> code = Patcher.RequireIl(instructions, sha, name);
        int sites = 0;
        for (int i = 0; i < code.Count; i++)
        {
            if (code[i].operand is not MethodInfo { IsGenericMethod: true } m || m.GetGenericMethodDefinition() != VanillaRemoveAll) continue;
            if (i + 1 >= code.Count || code[i + 1].opcode != OpCodes.Pop || code[i + 1].labels.Count != 0 || code[i + 1].blocks.Count != 0)
                throw new InvalidOperationException($"{name}: RemoveAll result is used");
            code[i].opcode = OpCodes.Call;
            code[i].operand = Replacement.MakeGenericMethod(m.GetGenericArguments());
            code[i + 1].opcode = OpCodes.Nop;
            sites++;
        }
        if (sites != expected) throw new InvalidOperationException($"{name}: {sites} RemoveAll calls, expected {expected}");
        return code;
    }

    internal static class CopyMetadataHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            ValidateCopyMetadataNative();
            _ = Patcher.RequireIl(instructions, CopyMetadataIlSha256, "ShipMetadata.CopyPartMetadataFrom");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SplitAlloc), nameof(CopyPartMetadataFrom))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    internal static class CopyRolesHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, CopyRolesIlSha256, "RoleManager.CopyRolesFrom");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SplitAlloc), nameof(CopyRolesFrom))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    internal static class CloneRoleHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            ValidateCloneRoleNative();
            _ = Patcher.RequireIl(instructions, CloneRoleIlSha256, "Role.Clone");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(SplitAlloc), nameof(CloneRole))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    private static class Pool<T>
    {
        internal static List<T>? Free;
    }

    /// <summary>
    /// <c>_ = Algorithms.RemoveAll(collection, predicate)</c> without the result list: same predicate and Remove calls in the
    /// same order. The list is reused per T (taken atomically, so nested or concurrent calls get their own); after an
    /// exception it is simply not returned. Bypasses <c>ReversibleMultiDictionary.GetEnumerator</c>'s <c>yield return</c>.
    /// </summary>
    public static void RemoveAll<T>(ICollection<T>? collection, Predicate<T>? predicate)
    {
        if (collection == null || predicate == null || collection is IList<T> || collection.IsReadOnly
            || HasForeignPatches(RemoveAllMethods<T>.Vanilla))
        {
            _ = Algorithms.RemoveAll(collection!, predicate!);
            return;
        }
        if (typeof(T) == typeof(KeyValuePair<PartSaveData, PartSaveData>)
            && collection is ReversibleMultiDictionary<PartSaveData, PartSaveData> multi)
        {
            RemoveAllMulti(multi, Unsafe.As<Predicate<KeyValuePair<PartSaveData, PartSaveData>>>(predicate));
            return;
        }
        List<T> removed = Interlocked.Exchange(ref Pool<T>.Free, null) ?? [];
        foreach (T item in collection)
        {
            if (predicate(item)) removed.Add(item);
        }
        for (int i = 0; i < removed.Count; i++) collection.Remove(removed[i]);
        removed.Clear();
        Volatile.Write(ref Pool<T>.Free, removed);
    }

    /// <summary>Reads <c>ReversibleMultiDictionary._forward</c> directly in exact vanilla order, avoiding its <c>yield return</c> state machine.</summary>
    internal static void RemoveAllMulti<TKey, TValue>(ReversibleMultiDictionary<TKey, TValue> dict, Predicate<KeyValuePair<TKey, TValue>> predicate)
        where TKey : notnull
    {
        if (dict.GetType() != typeof(ReversibleMultiDictionary<TKey, TValue>)
            || HasForeignPatches(MultiDictMethods<TKey, TValue>.RemoveAllBypassed))
        {
            _ = Algorithms.RemoveAll(dict, predicate);
            return;
        }
        List<KeyValuePair<TKey, TValue>> removed = Interlocked.Exchange(ref Pool<KeyValuePair<TKey, TValue>>.Free, null) ?? [];
        foreach (KeyValuePair<TKey, HashSet<TValue>> entry in dict._forward)
        {
            TKey key = entry.Key;
            foreach (TValue value in entry.Value)
            {
                var pair = new KeyValuePair<TKey, TValue>(key, value);
                if (predicate(pair)) removed.Add(pair);
            }
        }
        for (int i = 0; i < removed.Count; i++) dict.Remove(removed[i].Key, removed[i].Value);
        removed.Clear();
        Volatile.Write(ref Pool<KeyValuePair<TKey, TValue>>.Free, removed);
    }

    /// <summary>
    /// Direct copy of <c>PartStateDictionary</c> backing dictionaries without <c>GetEnumerator</c>'s <c>yield return</c> or
    /// resize churn, preserving exact vanilla <c>Set</c> semantics (including overwriting non-empty destination keys and
    /// dropping redundant blueprint states equal to physical states) and exact insertion order.
    /// Allowlisted in <see cref="BlueprintToggleUpdates.OwnWriters"/>; called only from <see cref="CopyPartMetadataFrom"/>.
    /// </summary>
    internal static void CopyPartStates<TKey, TState>(PartStateDictionary<TKey, TState> src, PartStateDictionary<TKey, TState> dst)
        where TKey : notnull
        where TState : struct, IEquatable<TState>
    {
        if (src.GetType() != typeof(PartStateDictionary<TKey, TState>)
            || dst.GetType() != typeof(PartStateDictionary<TKey, TState>)
            || HasForeignPatches(PartStateMethods<TKey, TState>.Bypassed))
        {
            foreach (KeyValuePair<TKey, (TState? State, TState? BlueprintState)> kv in src)
            {
                dst.Set(kv.Key, kv.Value.State);
                dst.Set(kv.Key, kv.Value.BlueprintState, blueprintMode: true);
            }
            return;
        }
        Dictionary<TKey, TState> srcStates = src._states;
        Dictionary<TKey, TState> srcBlueprint = src._blueprintStates;
        Dictionary<TKey, TState> dstStates = dst._states;
        Dictionary<TKey, TState> dstBlueprint = dst._blueprintStates;
        if (srcStates.Count > 0) dstStates.EnsureCapacity(dstStates.Count + srcStates.Count);
        if (srcBlueprint.Count == 0)
        {
            bool hadDstBlueprint = dstBlueprint.Count != 0;
            foreach (KeyValuePair<TKey, TState> kv in srcStates)
            {
                dstStates[kv.Key] = kv.Value;
                if (hadDstBlueprint) dstBlueprint.Remove(kv.Key);
            }
            return;
        }
        dstBlueprint.EnsureCapacity(dstBlueprint.Count + srcBlueprint.Count);
        bool dstBpNonEmpty = dstBlueprint.Count != 0;
        foreach (KeyValuePair<TKey, TState> kv in srcStates)
        {
            dstStates[kv.Key] = kv.Value;
            if (srcBlueprint.TryGetValue(kv.Key, out TState bp) && !kv.Value.Equals(bp))
            {
                dstBlueprint[kv.Key] = bp;
            }
            else if (dstBpNonEmpty)
            {
                dstBlueprint.Remove(kv.Key);
            }
        }
        foreach (KeyValuePair<TKey, TState> kv in srcBlueprint)
        {
            if (!srcStates.ContainsKey(kv.Key))
            {
                dstStates.Remove(kv.Key);
                dstBlueprint[kv.Key] = kv.Value;
            }
        }
    }

    /// <summary>Copies a <c>ReversibleMultiDictionary</c> by reading <c>_forward</c> directly and pre-sizing target dicts and sets.</summary>
    internal static void CopyReversibleMultiDictionary<TKey, TValue>(ReversibleMultiDictionary<TKey, TValue> src, ReversibleMultiDictionary<TKey, TValue> dst)
        where TKey : notnull
        where TValue : notnull
    {
        if (src.GetType() != typeof(ReversibleMultiDictionary<TKey, TValue>)
            || dst.GetType() != typeof(ReversibleMultiDictionary<TKey, TValue>)
            || HasForeignPatches(MultiDictMethods<TKey, TValue>.CopyBypassed))
        {
            foreach (KeyValuePair<TKey, TValue> kv in src) dst.Add(kv.Key, kv.Value);
            return;
        }
        Dictionary<TKey, HashSet<TValue>> srcForward = src._forward;
        if (srcForward.Count == 0) return;
        Dictionary<TKey, HashSet<TValue>> dstForward = dst._forward;
        Dictionary<TValue, HashSet<TKey>> srcReverse = src._reverse;
        Dictionary<TValue, HashSet<TKey>> dstReverse = dst._reverse;
        dstForward.EnsureCapacity(dstForward.Count + srcForward.Count);
        dstReverse.EnsureCapacity(dstReverse.Count + srcReverse.Count);
        IEqualityComparer<TKey> keyComparer = dst.KeyComparer;
        IEqualityComparer<TValue> valueComparer = dst.ValueComparer;
        foreach (KeyValuePair<TKey, HashSet<TValue>> kv in srcForward)
        {
            HashSet<TValue> srcValues = kv.Value;
            if (srcValues.Count == 0) continue;
            TKey key = kv.Key;
            if (!dstForward.TryGetValue(key, out HashSet<TValue>? dstValues))
            {
                dstValues = new HashSet<TValue>(srcValues.Count, valueComparer);
                dstForward.Add(key, dstValues);
            }
            else
            {
                dstValues.EnsureCapacity(dstValues.Count + srcValues.Count);
            }
            foreach (TValue value in srcValues)
            {
                if (!dstValues.Add(value))
                {
                    throw new ArgumentException("The same key/value pair already exists.");
                }
                if (!dstReverse.TryGetValue(value, out HashSet<TKey>? dstKeys))
                {
                    int cap = srcReverse.TryGetValue(value, out HashSet<TKey>? srcKeys) ? srcKeys.Count : 0;
                    dstKeys = new HashSet<TKey>(cap, keyComparer);
                    dstReverse.Add(value, dstKeys);
                }
                dstKeys.Add(key);
                dst.Count++;
            }
        }
    }

    /// <summary>Copies a <c>ReversibleDictionary</c> with pre-sized forward/reverse storage in exact <c>_forward</c> order.</summary>
    internal static void CopyReversibleDictionary<TKey, TValue>(ReversibleDictionary<TKey, TValue> src, ReversibleDictionary<TKey, TValue> dst)
        where TKey : notnull
        where TValue : notnull
    {
        if (src.GetType() != typeof(ReversibleDictionary<TKey, TValue>)
            || dst.GetType() != typeof(ReversibleDictionary<TKey, TValue>)
            || HasForeignPatches(RevDictMethods<TKey, TValue>.Bypassed))
        {
            foreach (KeyValuePair<TKey, TValue> kv in src) dst.Add(kv.Key, kv.Value);
            return;
        }
        Dictionary<TKey, TValue> srcForward = src._forward;
        if (srcForward.Count == 0) return;
        Dictionary<TKey, TValue> dstForward = dst._forward;
        Dictionary<TValue, HashSet<TKey>> srcReverse = src._reverse;
        Dictionary<TValue, HashSet<TKey>> dstReverse = dst._reverse;
        dstForward.EnsureCapacity(dstForward.Count + srcForward.Count);
        dstReverse.EnsureCapacity(dstReverse.Count + srcReverse.Count);
        IEqualityComparer<TKey> keyComparer = dst.KeyComparer;
        foreach (KeyValuePair<TKey, TValue> kv in srcForward)
        {
            dstForward.Add(kv.Key, kv.Value);
            if (!dstReverse.TryGetValue(kv.Value, out HashSet<TKey>? dstKeys))
            {
                int cap = srcReverse.TryGetValue(kv.Value, out HashSet<TKey>? srcKeys) ? srcKeys.Count : 0;
                dstKeys = new HashSet<TKey>(cap, keyComparer);
                dstReverse.Add(kv.Value, dstKeys);
            }
            dstKeys.Add(kv.Key);
        }
    }

    private static void CopyDictionary<TKey, TValue>(Dictionary<TKey, TValue> src, Dictionary<TKey, TValue> dst)
        where TKey : notnull
    {
        if (src.Count == 0) return;
        dst.EnsureCapacity(dst.Count + src.Count);
        foreach (KeyValuePair<TKey, TValue> kv in src) dst.Add(kv.Key, kv.Value);
    }

    /// <summary>Replacement body for <c>ShipMetadata.CopyPartMetadataFrom</c>: pre-sizes all collections and avoids iterator allocs.</summary>
    internal static void CopyPartMetadataFrom(ShipMetadata dst, ShipMetadata other)
    {
        if (other == null) throw new ArgumentNullException("other");
        dst.BuildMirrorEnabled = other.BuildMirrorEnabled;
        dst.BuildMirrorAxis = other.BuildMirrorAxis;
        dst.BuildCenterlineX = other.BuildCenterlineX;
        dst.BuildCenterlineY = other.BuildCenterlineY;
        dst.BuildCenterlineNESW = other.BuildCenterlineNESW;
        dst.BuildCenterlineNWSE = other.BuildCenterlineNWSE;
        if (other.PartControlGroups.Count > 0)
        {
            dst.PartControlGroups.EnsureCapacity(dst.PartControlGroups.Count + other.PartControlGroups.Count);
            foreach (KeyValuePair<int, HashSet<PartSaveData>> kv in other.PartControlGroups)
            {
                HashSet<PartSaveData> srcSet = kv.Value;
                if (srcSet.Count == 0) continue;
                if (!dst.PartControlGroups.TryGetValue(kv.Key, out HashSet<PartSaveData>? dstSet))
                {
                    dstSet = new HashSet<PartSaveData>(srcSet.Count);
                    dst.PartControlGroups.Add(kv.Key, dstSet);
                }
                else
                {
                    dstSet.EnsureCapacity(dstSet.Count + srcSet.Count);
                }
                foreach (PartSaveData item in srcSet) dstSet.Add(item);
            }
        }
        CopyPartStates(other.PartUIToggleStates, dst.PartUIToggleStates);
        CopyPartStates(other.PartUIColorValues, dst.PartUIColorValues);
        CopyDictionary(other.CrewSourceRoles, dst.CrewSourceRoles);
        CopyReversibleMultiDictionary(other.CrewSourceTargets, dst.CrewSourceTargets);
        CopyReversibleMultiDictionary(other.ResourceSupplierTargets, dst.ResourceSupplierTargets);
        CopyDictionary(other.FlexResourceGridTypes, dst.FlexResourceGridTypes);
        CopyDictionary(other.ResourceConsumptionToggles, dst.ResourceConsumptionToggles);
        CopyDictionary(other.ResourceSupplyToggles, dst.ResourceSupplyToggles);
        CopyReversibleDictionary(other.WeaponSelfTargets, dst.WeaponSelfTargets);
        CopyDictionary(other.WeaponDirectControlBindings, dst.WeaponDirectControlBindings);
        if (other.CustomWeaponCoverages.Count > 0)
        {
            dst.CustomWeaponCoverages.EnsureCapacity(dst.CustomWeaponCoverages.Count + other.CustomWeaponCoverages.Count);
            foreach (KeyValuePair<(PartSaveData Part, ID<PartComponentRules> ComponentID), MPValue<WeaponCoverage>> kv in other.CustomWeaponCoverages)
            {
                if (kv.Value.Confirmed != default(WeaponCoverage))
                {
                    dst.CustomWeaponCoverages.Add(kv.Key, new MPValue<WeaponCoverage>(kv.Value.Confirmed));
                }
            }
        }
        dst.FormationOrder = other.FormationOrder;
        dst.FlightDirection = other.FlightDirection;
        dst.DefaultAttackRadius = new MPValue<float?>(other.DefaultAttackRadius.Confirmed);
        dst.DefaultAttackRotation = new MPValue<Direction?>(other.DefaultAttackRotation.Confirmed);
        dst.DefaultAttackFollowAngle = new MPValue<Direction?>(other.DefaultAttackFollowAngle.Confirmed);
        dst.BannedResourceTypes = other.BannedResourceTypes != null ? new HashSet<ID<ResourceRules>>(other.BannedResourceTypes) : null;
        dst.ResourceLimits = other.ResourceLimits != null ? new Dictionary<ID<ResourceRules>, MPValue<int>>(other.ResourceLimits) : null;
        dst.ResourceDesires = other.ResourceDesires != null ? new Dictionary<ID<ResourceRules>, MPValue<int>>(other.ResourceDesires) : null;
    }

    /// <summary>Replacement body for <c>RoleManager.CopyRolesFrom</c>: pre-sizes list and lookup dictionary.</summary>
    internal static void CopyRolesFrom(RoleManager dst, RoleManager other)
    {
        if (other == null) throw new ArgumentNullException("other");
        dst._rolesInOrder.Clear();
        dst._rolesByID.Clear();
        List<Role> src = other._rolesInOrder;
        int count = src.Count;
        if (count == 0) return;
        dst._rolesInOrder.EnsureCapacity(count);
        dst._rolesByID.EnsureCapacity(count);
        for (int i = 0; i < count; i++)
        {
            Role role = src[i].Clone();
            dst._rolesInOrder.Add(role);
            dst._rolesByID.Add(role.ID, role);
        }
    }

    /// <summary>Replacement body for <c>Role.Clone</c>: pre-sizes <c>Priorities</c> and avoids <c>AddRange</c> enumerator boxing.</summary>
    internal static Role CloneRole(Role source, int? newID)
    {
        var role = new Role(newID ?? source.ID, source.Name, source.Color.Confirmed);
        if (HasForeignPatches(CloneRoleAddRange))
        {
            role.Priorities.AddRange(source.Priorities);
        }
        else
        {
            Dictionary<PriorityKey, int> srcPriorities = source.Priorities;
            if (srcPriorities.Count > 0)
            {
                Dictionary<PriorityKey, int> dstPriorities = role.Priorities;
                dstPriorities.EnsureCapacity(srcPriorities.Count);
                foreach (KeyValuePair<PriorityKey, int> kv in srcPriorities)
                {
                    dstPriorities.Add(kv.Key, kv.Value);
                }
            }
        }
        role.AssignmentPriority = source.AssignmentPriority;
        role.AutoFillFromLower = source.AutoFillFromLower;
        return role;
    }
}
