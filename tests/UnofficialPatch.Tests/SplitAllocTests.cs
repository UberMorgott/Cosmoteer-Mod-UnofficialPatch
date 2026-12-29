using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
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
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class SplitAllocTests
{
    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(SplitAlloc.IsRequested("0"));
        Assert.True(SplitAlloc.IsRequested(null));
        Assert.True(SplitAlloc.IsRequested("1"));
        Assert.Equal(5, SplitAlloc.Patches.Length);
    }

    /// <summary>Against the real game IL: RemoveAll sites rewrite cleanly and copy/clone transpilers pin real game IL.</summary>
    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        foreach (MethodBase target in new MethodBase[] { SplitAlloc.Cull, SplitAlloc.ToggleRemoveAll })
        {
            List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(target);
            List<CodeInstruction> code = SplitAlloc.Transpiler(PatchProcessor.GetOriginalInstructions(target), target).ToList();
            Assert.Equal(original.Count, code.Count);
            int calls = 0;
            for (int i = 0; i < code.Count; i++)
            {
                Assert.Equal(original[i].labels.Count, code[i].labels.Count);
                if (code[i].opcode == original[i].opcode && code[i].operand?.ToString() == original[i].operand?.ToString()) continue;
                if (original[i].opcode == OpCodes.Pop)
                {
                    Assert.Equal(OpCodes.Nop, code[i].opcode);
                    continue;
                }
                var vanilla = Assert.IsAssignableFrom<MethodInfo>(original[i].operand);
                var ours = Assert.IsAssignableFrom<MethodInfo>(code[i].operand);
                Assert.Equal(SplitAlloc.VanillaRemoveAll, vanilla.GetGenericMethodDefinition());
                Assert.Equal(nameof(SplitAlloc.RemoveAll), ours.Name);
                Assert.Equal(typeof(SplitAlloc), ours.DeclaringType);
                Assert.Equal(vanilla.GetGenericArguments(), ours.GetGenericArguments());
                Assert.Equal(OpCodes.Pop, original[i + 1].opcode);
                calls++;
            }
            Assert.Equal(target == SplitAlloc.Cull ? 9 : 2, calls);
        }
        Assert.Equal(4, SplitAlloc.CopyMetadataHook.Transpiler(PatchProcessor.GetOriginalInstructions(SplitAlloc.CopyMetadataTarget)).Count());
        Assert.Equal(4, SplitAlloc.CopyRolesHook.Transpiler(PatchProcessor.GetOriginalInstructions(SplitAlloc.CopyRolesTarget)).Count());
        Assert.Equal(4, SplitAlloc.CloneRoleHook.Transpiler(PatchProcessor.GetOriginalInstructions(SplitAlloc.CloneRoleTarget)).Count());

        Assert.False(SharedGenericRetarget.IsShared(SplitAlloc.Cull));
        Assert.True(SharedGenericRetarget.IsShared(SplitAlloc.ToggleRemoveAll));
        Assert.False(SharedGenericRetarget.IsShared(SplitAlloc.CopyMetadataTarget));
        Assert.False(SharedGenericRetarget.IsShared(SplitAlloc.CopyRolesTarget));
        Assert.False(SharedGenericRetarget.IsShared(SplitAlloc.CloneRoleTarget));
    }

    [Fact]
    public void TranspilerRejectsChangedIl()
    {
        List<CodeInstruction> cull = PatchProcessor.GetOriginalInstructions(SplitAlloc.Cull);
        cull.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => SplitAlloc.Transpiler(cull, SplitAlloc.Cull).ToList());

        List<CodeInstruction> copyMeta = PatchProcessor.GetOriginalInstructions(SplitAlloc.CopyMetadataTarget);
        copyMeta.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => SplitAlloc.CopyMetadataHook.Transpiler(copyMeta).ToList());

        List<CodeInstruction> copyRoles = PatchProcessor.GetOriginalInstructions(SplitAlloc.CopyRolesTarget);
        copyRoles.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => SplitAlloc.CopyRolesHook.Transpiler(copyRoles).ToList());

        List<CodeInstruction> cloneRole = PatchProcessor.GetOriginalInstructions(SplitAlloc.CloneRoleTarget);
        cloneRole.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => SplitAlloc.CloneRoleHook.Transpiler(cloneRole).ToList());
    }

    [Fact]
    public void OwnAssemblyPassesBlueprintToggleIlAudit()
    {
        Assert.Null(BlueprintToggleUpdates.ScanAssembly(typeof(SplitAlloc).Assembly));
    }

    [Fact]
    public void NativeContractsArePinned() => SplitAlloc.ValidateNative();

    private static int _foreignHits;
    private static void CountForeignPrefix() => _foreignHits++;

    [Fact]
    public void ForeignPatchesOnBypassedMethodsFallBackToVanilla()
    {
        const string foreignId = "unofficialpatch.tests.foreign-splitalloc";
        var foreign = new Harmony(foreignId);
        var prefix = new HarmonyMethod(typeof(SplitAllocTests), nameof(CountForeignPrefix));

        // 1. PartStateDictionary.Set
        MethodInfo psdSet = AccessTools.Method(typeof(PartStateDictionary<int, int>), nameof(PartStateDictionary<int, int>.Set))!;
        var srcPsd = new PartStateDictionary<int, int>();
        srcPsd.Set(1, 10);
        srcPsd.Set(2, 20);
        srcPsd.Set(2, 21, blueprintMode: true);
        srcPsd.Set(3, 31, blueprintMode: true);
        try
        {
            _foreignHits = 0;
            foreign.Patch(psdSet, prefix: prefix);
            Assert.True(SplitAlloc.HasForeignPatches(psdSet));
            var dstPsd = new PartStateDictionary<int, int>();
            SplitAlloc.CopyPartStates(srcPsd, dstPsd);
            Assert.Equal(6, _foreignHits); // 3 keys * (physical + blueprint)
            Assert.Equal(srcPsd.ToList(), dstPsd.ToList());
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }
        Assert.False(SplitAlloc.HasForeignPatches(psdSet));

        // 2. ReversibleMultiDictionary.Add
        MethodInfo multiAdd = AccessTools.Method(typeof(ReversibleMultiDictionary<int, int>), nameof(ReversibleMultiDictionary<int, int>.Add), [typeof(int), typeof(int)])!;
        var srcMulti = new ReversibleMultiDictionary<int, int>();
        srcMulti.Add(1, 10);
        srcMulti.Add(1, 20);
        srcMulti.Add(2, 30);
        try
        {
            _foreignHits = 0;
            foreign.Patch(multiAdd, prefix: prefix);
            Assert.True(SplitAlloc.HasForeignPatches(multiAdd));
            var dstMulti = new ReversibleMultiDictionary<int, int>();
            SplitAlloc.CopyReversibleMultiDictionary(srcMulti, dstMulti);
            Assert.Equal(3, _foreignHits);
            Assert.Equal(srcMulti.ToList(), dstMulti.ToList());
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }

        // 3. ReversibleMultiDictionary.GetEnumerator (RemoveAllMulti fallback)
        MethodInfo multiGetEnum = AccessTools.Method(typeof(ReversibleMultiDictionary<int, int>), nameof(ReversibleMultiDictionary<int, int>.GetEnumerator), Type.EmptyTypes)!;
        try
        {
            _foreignHits = 0;
            foreign.Patch(multiGetEnum, prefix: prefix);
            var targetMulti = new ReversibleMultiDictionary<int, int>();
            targetMulti.Add(1, 10);
            targetMulti.Add(2, 20);
            SplitAlloc.RemoveAllMulti(targetMulti, kv => kv.Key == 1);
            Assert.Equal(1, _foreignHits);
            Assert.Equal([new KeyValuePair<int, int>(2, 20)], targetMulti.ToList());
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }

        // 4. ReversibleDictionary.Add
        MethodInfo revAdd = AccessTools.Method(typeof(ReversibleDictionary<int, int>), nameof(ReversibleDictionary<int, int>.Add), [typeof(int), typeof(int)])!;
        var srcRev = new ReversibleDictionary<int, int> { [1] = 10, [2] = 20 };
        try
        {
            _foreignHits = 0;
            foreign.Patch(revAdd, prefix: prefix);
            Assert.True(SplitAlloc.HasForeignPatches(revAdd));
            var dstRev = new ReversibleDictionary<int, int>();
            SplitAlloc.CopyReversibleDictionary(srcRev, dstRev);
            Assert.Equal(2, _foreignHits);
            Assert.Equal(srcRev.ToList(), dstRev.ToList());
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }

        // 5. ExtensionsICollection.AddRange (CloneRole fallback)
        var role = new Role(5, "Techs", Color.White) { AssignmentPriority = 7, AutoFillFromLower = true };
        role.Priorities.Add(new PriorityKey(default, new ID<PartComponentRules>("p1")), 4);
        try
        {
            _foreignHits = 0;
            foreign.Patch(SplitAlloc.CloneRoleAddRange, prefix: prefix);
            Assert.True(SplitAlloc.HasForeignPatches(SplitAlloc.CloneRoleAddRange));
            Role cloned = SplitAlloc.CloneRole(role, 99);
            Assert.Equal(1, _foreignHits);
            Assert.Equal(99, cloned.ID);
            Assert.Equal(role.Priorities.ToList(), cloned.Priorities.ToList());
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }

        // 6. Own HarmonyId must NOT trigger foreign fallback.
        var own = new Harmony(Patcher.HarmonyId);
        try
        {
            own.Patch(revAdd, prefix: prefix);
            Assert.False(SplitAlloc.HasForeignPatches(revAdd));
        }
        finally
        {
            own.Unpatch(revAdd, HarmonyPatchType.All, Patcher.HarmonyId);
        }
    }

    /// <summary>Records every Remove (and forwards it), so the Remove order is compared too.</summary>
    private sealed class Logged<T>(ICollection<T> inner, List<string> log) : ICollection<T>
    {
        public int Count => inner.Count;
        public bool IsReadOnly => inner.IsReadOnly;
        public void Add(T item) => inner.Add(item);
        public void Clear() => inner.Clear();
        public bool Contains(T item) => inner.Contains(item);
        public void CopyTo(T[] array, int arrayIndex) => inner.CopyTo(array, arrayIndex);
        public IEnumerator<T> GetEnumerator() => inner.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool Remove(T item)
        {
            log.Add("remove " + item);
            return inner.Remove(item);
        }
    }

    /// <summary>Same dictionary history (adds and removes, so a free list) in both; returns it.</summary>
    private static Dictionary<int, int> Build(int seed)
    {
        var rng = new Random(seed);
        var dict = new Dictionary<int, int>();
        for (int step = 0; step < 400; step++)
        {
            int key = rng.Next(300);
            if (rng.Next(3) == 0) dict.Remove(key);
            else dict[key] = rng.Next(1000);
        }
        return dict;
    }

    private static ReversibleMultiDictionary<int, int> BuildMulti(int seed)
    {
        var rng = new Random(seed);
        var dict = new ReversibleMultiDictionary<int, int>();
        for (int step = 0; step < 400; step++)
        {
            int key = rng.Next(60), value = rng.Next(60);
            if (rng.Next(3) == 0) dict.Remove(key, value);
            else if (!dict.Contains(key, value)) dict.Add(key, value);
        }
        return dict;
    }

    private static List<string> Run<T>(ICollection<T> collection, Func<T, bool> keep, bool pooled)
    {
        var log = new List<string>();
        var logged = new Logged<T>(collection, log);
        Predicate<T> predicate = item =>
        {
            log.Add("test " + item);
            return !keep(item);
        };
        if (pooled) SplitAlloc.RemoveAll(logged, predicate);
        else log.Add("result " + string.Join(",", Algorithms.RemoveAll(logged, predicate)));
        return log;
    }

    /// <summary>Pooled vs vanilla: predicate and Remove calls in the same order, same contents, same order after later adds.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void SameCallsAndOrderAsVanilla(int seed)
    {
        for (int round = 0; round < 3; round++) // later rounds reuse the pooled list
        {
            Dictionary<int, int> vanilla = Build(seed + round), pooled = Build(seed + round);
            Func<KeyValuePair<int, int>, bool> keep = kvp => (kvp.Key * 7 + kvp.Value) % 3 != 0;
            List<string> vanillaLog = Run(vanilla, keep, pooled: false);
            List<string> pooledLog = Run(pooled, keep, pooled: true);
            Assert.Contains(pooledLog, l => l.StartsWith("remove", StringComparison.Ordinal));
            Assert.Equal(vanillaLog.Where(l => !l.StartsWith("result", StringComparison.Ordinal)), pooledLog);
            for (int i = 0; i < 50; i++)
            {
                vanilla[1000 + i] = i;
                pooled[1000 + i] = i;
            }
            Assert.Equal(vanilla.ToList(), pooled.ToList()); // enumeration order, free-list reuse included

            ReversibleMultiDictionary<int, int> multiVanilla = BuildMulti(seed + round), multiPooled = BuildMulti(seed + round);
            Func<KeyValuePair<int, int>, bool> keepPair = kvp => (kvp.Key + kvp.Value) % 4 != 0;
            List<string> multiVanillaLog = Run(multiVanilla, keepPair, pooled: false);
            Assert.Equal(multiVanillaLog.Where(l => !l.StartsWith("result", StringComparison.Ordinal)), Run(multiPooled, keepPair, pooled: true));
            Assert.Equal(multiVanilla.ToList(), multiPooled.ToList());

            // Direct _forward path (RemoveAllMulti) matches vanilla predicate order and final contents.
            ReversibleMultiDictionary<int, int> directVanilla = BuildMulti(seed + round), directFast = BuildMulti(seed + round);
            var vanillaSeen = new List<KeyValuePair<int, int>>();
            var fastSeen = new List<KeyValuePair<int, int>>();
            _ = Algorithms.RemoveAll(directVanilla, kvp => { vanillaSeen.Add(kvp); return !keepPair(kvp); });
            SplitAlloc.RemoveAllMulti(directFast, kvp => { fastSeen.Add(kvp); return !keepPair(kvp); });
            Assert.Equal(vanillaSeen, fastSeen);
            Assert.Equal(directVanilla.Count, directFast.Count);
            Assert.Equal(directVanilla.ToList(), directFast.ToList());
            Assert.Equal(directVanilla.Values.ToList(), directFast.Values.ToList());
        }
    }

    [Fact]
    public void ListArrayAndBadArgumentsTakeVanilla()
    {
        var vanilla = Enumerable.Range(0, 20).ToList();
        var pooled = Enumerable.Range(0, 20).ToList();
        _ = Algorithms.RemoveAll(vanilla, i => i % 3 == 0);
        SplitAlloc.RemoveAll(pooled, i => i % 3 == 0);
        Assert.Equal(vanilla, pooled);
        Assert.Throws<ArgumentNullException>(() => SplitAlloc.RemoveAll<int>(null!, _ => true));
        Assert.Throws<ArgumentNullException>(() => SplitAlloc.RemoveAll(new HashSet<int>(), null!));
        Assert.Throws<ArgumentException>(() => SplitAlloc.RemoveAll(new System.Collections.ObjectModel.ReadOnlyCollection<int>([1, 2]), _ => true));
    }

    /// <summary>A predicate that throws leaves the collection as vanilla does; a nested call on the same T gets its own list.</summary>
    [Fact]
    public void ThrowingAndNestedCalls()
    {
        var set = new HashSet<int>(Enumerable.Range(0, 10));
        Assert.Throws<InvalidOperationException>(() => SplitAlloc.RemoveAll(set, i => i == 5 ? throw new InvalidOperationException() : i < 3));
        Assert.Equal(10, set.Count);
        var inner = new HashSet<int>(Enumerable.Range(0, 10));
        SplitAlloc.RemoveAll(set, i =>
        {
            if (i == 0) SplitAlloc.RemoveAll(inner, j => j % 2 == 0);
            return i >= 5;
        });
        Assert.Equal(Enumerable.Range(0, 5), set.Order());
        Assert.Equal([1, 3, 5, 7, 9], inner.Order());
    }

    /// <summary>Direct PartStateDictionary copy matches vanilla Set(state) + Set(bp, true) in contents and exact order.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CopyPartStatesMatchesVanilla(bool nonEmptyDestination)
    {
        var src = new PartStateDictionary<int, int>();
        src.Set(1, 10);
        src.Set(2, 20);
        src.Set(2, 21, blueprintMode: true);
        src.Set(3, 31, blueprintMode: true); // blueprint-only
        src.Set(4, 40);
        // Simulate deserialized redundant blueprint entry equal to physical state.
        src._states[5] = 50;
        src._blueprintStates[5] = 50;
        src.Set(6, 60);
        src.Set(6, 62, blueprintMode: true);

        PartStateDictionary<int, int> vanillaDst = new(), fastDst = new();
        if (nonEmptyDestination)
        {
            foreach (PartStateDictionary<int, int> d in new[] { vanillaDst, fastDst })
            {
                d.Set(1, 99);
                d.Set(1, 100, blueprintMode: true); // should be removed by src(1, 10, null)
                d.Set(3, 30); // should be removed by src(3, null, 31)
                d.Set(99, 999); // untouched key
                d.Set(99, 998, blueprintMode: true);
            }
        }

        foreach (KeyValuePair<int, (int? State, int? BlueprintState)> kv in src)
        {
            vanillaDst.Set(kv.Key, kv.Value.State);
            vanillaDst.Set(kv.Key, kv.Value.BlueprintState, blueprintMode: true);
        }
        SplitAlloc.CopyPartStates(src, fastDst);

        Assert.Equal(vanillaDst._states.ToList(), fastDst._states.ToList());
        Assert.Equal(vanillaDst._blueprintStates.ToList(), fastDst._blueprintStates.ToList());
        Assert.Equal(vanillaDst.ToList(), fastDst.ToList());
    }

    [Fact]
    public void CopyReversibleCollectionsMatchVanilla()
    {
        ReversibleMultiDictionary<int, int> srcMulti = BuildMulti(42);
        var vanillaMulti = new ReversibleMultiDictionary<int, int>();
        var fastMulti = new ReversibleMultiDictionary<int, int>();
        foreach (KeyValuePair<int, int> kv in srcMulti) vanillaMulti.Add(kv.Key, kv.Value);
        SplitAlloc.CopyReversibleMultiDictionary(srcMulti, fastMulti);
        Assert.Equal(vanillaMulti.Count, fastMulti.Count);
        Assert.Equal(vanillaMulti.ToList(), fastMulti.ToList());
        Assert.Equal(vanillaMulti.Values.ToList(), fastMulti.Values.ToList());
        foreach (int v in vanillaMulti.Values) Assert.Equal(vanillaMulti.GetKeys(v).ToList(), fastMulti.GetKeys(v).ToList());
        // Duplicate key/value throws ArgumentException as in vanilla.
        Assert.Throws<ArgumentException>(() => SplitAlloc.CopyReversibleMultiDictionary(srcMulti, fastMulti));

        var srcRev = new ReversibleDictionary<int, int> { [1] = 10, [2] = 10, [3] = 20, [4] = 30 };
        var vanillaRev = new ReversibleDictionary<int, int>();
        var fastRev = new ReversibleDictionary<int, int>();
        foreach (KeyValuePair<int, int> kv in srcRev) vanillaRev.Add(kv.Key, kv.Value);
        SplitAlloc.CopyReversibleDictionary(srcRev, fastRev);
        Assert.Equal(vanillaRev.ToList(), fastRev.ToList());
        Assert.Equal(vanillaRev.Reversed.Keys.ToList(), fastRev.Reversed.Keys.ToList());
        foreach (int v in vanillaRev.Reversed.Keys) Assert.Equal(vanillaRev.GetKeys(v).ToList(), fastRev.GetKeys(v).ToList());
    }

    [Fact]
    public void CopyRolesAndCloneRoleMatchVanilla()
    {
        var role1 = new Role(1, "Pilots", new Color(1f, 0f, 0f, 1f)) { AssignmentPriority = 9, AutoFillFromLower = true };
        for (int i = 0; i < 20; i++) role1.Priorities.Add(new PriorityKey(default, new ID<PartComponentRules>("c" + i)), i);
        var role2 = new Role(2, "Gunners", new Color(0f, 1f, 0f, 1f)) { AssignmentPriority = 3, AutoFillFromLower = false };
        role2.Priorities.Add(new PriorityKey(default, new ID<PartComponentRules>("weapon")), 10);

        Role vanillaClone = role1.Clone(77);
        Role fastClone = SplitAlloc.CloneRole(role1, 77);
        Assert.Equal(vanillaClone.ID, fastClone.ID);
        Assert.Equal(vanillaClone.Name, fastClone.Name);
        Assert.Equal(vanillaClone.Color.Confirmed, fastClone.Color.Confirmed);
        Assert.Equal(vanillaClone.AssignmentPriority, fastClone.AssignmentPriority);
        Assert.Equal(vanillaClone.AutoFillFromLower, fastClone.AutoFillFromLower);
        Assert.Equal(vanillaClone.Priorities.ToList(), fastClone.Priorities.ToList());

        RoleManager srcMgr = MakeRoleManager(role1, role2);
        RoleManager vanillaMgr = MakeRoleManager();
        RoleManager fastMgr = MakeRoleManager();
        vanillaMgr.CopyRolesFrom(srcMgr);
        SplitAlloc.CopyRolesFrom(fastMgr, srcMgr);
        Assert.Equal(vanillaMgr.Count, fastMgr.Count);
        for (int i = 0; i < vanillaMgr.Count; i++)
        {
            Assert.Equal(vanillaMgr[i].ID, fastMgr[i].ID);
            Assert.Equal(vanillaMgr[i].Name, fastMgr[i].Name);
            Assert.Equal(vanillaMgr[i].Priorities.ToList(), fastMgr[i].Priorities.ToList());
            Assert.Same(fastMgr[i], fastMgr.GetRoleByID(fastMgr[i].ID));
        }
        Assert.Throws<ArgumentNullException>(() => SplitAlloc.CopyRolesFrom(fastMgr, null!));
    }

    [Fact]
    public void CopyPartMetadataFromMatchesVanilla()
    {
        ShipMetadata src = MakeMetadata();
        var p1 = new PartSaveData(new ID<PartRules>("reactor"), new IntVector2(1, 2), 0, false);
        var p2 = new PartSaveData(new ID<PartRules>("thruster"), new IntVector2(3, 4), 1, true);
        src.BuildMirrorEnabled = true;
        src.BuildMirrorAxis = MirrorAxis.Horizontal;
        src.PartControlGroups[1] = [p1, p2];
        src.PartControlGroups[2] = []; // empty set must not be copied
        src.PartUIToggleStates.Set((p1, new ID<PartToggleGuiRules>("fire")), 2);
        src.PartUIToggleStates.Set((p1, new ID<PartToggleGuiRules>("fire")), 3, blueprintMode: true);
        src.PartUIColorValues.Set((p2, new ID<PartColorGuiRules>("tint")), new Color(0.5f, 0.25f, 1f, 1f));
        src.CrewSourceRoles[p1] = 7;
        src.CrewSourceTargets.Add(p1, p2);
        src.ResourceSupplierTargets.Add(p2, p1);
        src.FlexResourceGridTypes[new IntVector2(5, 6)] = new ID<ResourceRules>("battery");
        src.ResourceConsumptionToggles[(p1, new ID<PartComponentRules>("c"))] = true;
        src.ResourceSupplyToggles[(p2, new ID<PartComponentRules>("s"))] = false;
        src.WeaponSelfTargets.Add((p1, new ID<PartComponentRules>("w")), p2);
        src.WeaponDirectControlBindings[(p1, new ID<PartComponentRules>("w"))] = 4;
        src.FormationOrder = 5;
        src.BannedResourceTypes = [new ID<ResourceRules>("steel")];
        src.ResourceLimits = new Dictionary<ID<ResourceRules>, MPValue<int>> { [new ID<ResourceRules>("steel")] = new MPValue<int>(50) };

        ShipMetadata vanilla = MakeMetadata();
        ShipMetadata fast = MakeMetadata();
        vanilla.CopyPartMetadataFrom(src);
        SplitAlloc.CopyPartMetadataFrom(fast, src);

        Assert.Equal(vanilla.BuildMirrorEnabled, fast.BuildMirrorEnabled);
        Assert.Equal(vanilla.BuildMirrorAxis, fast.BuildMirrorAxis);
        Assert.Equal(vanilla.PartControlGroups.Keys.ToList(), fast.PartControlGroups.Keys.ToList());
        Assert.Equal(vanilla.PartControlGroups[1].ToList(), fast.PartControlGroups[1].ToList());
        Assert.Equal(vanilla.PartUIToggleStates.ToList(), fast.PartUIToggleStates.ToList());
        Assert.Equal(vanilla.PartUIColorValues.ToList(), fast.PartUIColorValues.ToList());
        Assert.Equal(vanilla.CrewSourceRoles.ToList(), fast.CrewSourceRoles.ToList());
        Assert.Equal(vanilla.CrewSourceTargets.ToList(), fast.CrewSourceTargets.ToList());
        Assert.Equal(vanilla.ResourceSupplierTargets.ToList(), fast.ResourceSupplierTargets.ToList());
        Assert.Equal(vanilla.FlexResourceGridTypes.ToList(), fast.FlexResourceGridTypes.ToList());
        Assert.Equal(vanilla.ResourceConsumptionToggles.ToList(), fast.ResourceConsumptionToggles.ToList());
        Assert.Equal(vanilla.ResourceSupplyToggles.ToList(), fast.ResourceSupplyToggles.ToList());
        Assert.Equal(vanilla.WeaponSelfTargets.ToList(), fast.WeaponSelfTargets.ToList());
        Assert.Equal(vanilla.WeaponDirectControlBindings.ToList(), fast.WeaponDirectControlBindings.ToList());
        Assert.Equal(vanilla.FormationOrder, fast.FormationOrder);
        Assert.Equal(vanilla.BannedResourceTypes, fast.BannedResourceTypes);
        Assert.Equal(vanilla.ResourceLimits, fast.ResourceLimits);
        Assert.Null(fast.ResourceDesires);
        Assert.Throws<ArgumentNullException>(() => SplitAlloc.CopyPartMetadataFrom(fast, null!));
    }

    private static RoleManager MakeRoleManager(params Role[] roles)
    {
        var mgr = (RoleManager)RuntimeHelpers.GetUninitializedObject(typeof(RoleManager));
        AccessTools.Field(typeof(RoleManager), "_rolesInOrder").SetValue(mgr, new List<Role>(roles));
        AccessTools.Field(typeof(RoleManager), "_rolesByID").SetValue(mgr, roles.ToDictionary(r => r.ID));
        return mgr;
    }

    private static ShipMetadata MakeMetadata()
    {
        var meta = (ShipMetadata)RuntimeHelpers.GetUninitializedObject(typeof(ShipMetadata));
        SetBacking(meta, nameof(ShipMetadata.PartControlGroups), new Dictionary<int, HashSet<PartSaveData>>());
        SetBacking(meta, nameof(ShipMetadata.PartUIToggleStates), new PartStateDictionary<(PartSaveData, ID<PartToggleGuiRules>), int>());
        SetBacking(meta, nameof(ShipMetadata.PartUIColorValues), new PartStateDictionary<(PartSaveData, ID<PartColorGuiRules>), Color>());
        SetBacking(meta, nameof(ShipMetadata.CrewSourceRoles), new Dictionary<PartSaveData, int>());
        SetBacking(meta, nameof(ShipMetadata.CrewSourceTargets), new ReversibleMultiDictionary<PartSaveData, PartSaveData>());
        SetBacking(meta, nameof(ShipMetadata.ResourceSupplierTargets), new ReversibleMultiDictionary<PartSaveData, PartSaveData>());
        SetBacking(meta, nameof(ShipMetadata.FlexResourceGridTypes), new Dictionary<IntVector2, ID<ResourceRules>>());
        SetBacking(meta, nameof(ShipMetadata.ResourceConsumptionToggles), new Dictionary<(PartSaveData, ID<PartComponentRules>), bool>());
        SetBacking(meta, nameof(ShipMetadata.ResourceSupplyToggles), new Dictionary<(PartSaveData, ID<PartComponentRules>), bool>());
        SetBacking(meta, nameof(ShipMetadata.WeaponSelfTargets), new ReversibleDictionary<(PartSaveData, ID<PartComponentRules>), PartSaveData>());
        SetBacking(meta, nameof(ShipMetadata.WeaponDirectControlBindings), new Dictionary<(PartSaveData, ID<PartComponentRules>), int?>());
        SetBacking(meta, nameof(ShipMetadata.CustomWeaponCoverages), new Dictionary<(PartSaveData, ID<PartComponentRules>), MPValue<WeaponCoverage>>());
        return meta;
    }

    private static void SetBacking(object target, string prop, object? value) =>
        AccessTools.Field(target.GetType(), "<" + prop + ">k__BackingField").SetValue(target, value);
}
