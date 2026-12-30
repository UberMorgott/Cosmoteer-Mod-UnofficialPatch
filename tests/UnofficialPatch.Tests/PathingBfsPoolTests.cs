using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Crew.Pathing;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Ships.Parts;
using Halfling.Geometry;
using Halfling.Performance;
using Halfling.Pooling;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class PathingBfsPoolTests
{
    private const string TestId = "morgott.unofficialpatch.tests.pathingbfspool";

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(PathingBfsPool.IsRequested("0"));
        Assert.True(PathingBfsPool.IsRequested(null));
        Assert.True(PathingBfsPool.IsRequested("1"));
        Assert.Single(PathingBfsPool.Patches);
        Assert.Equal(PathingBfsPool.Target, PathingBfsPool.Patches[0].Target);
        Assert.False(SharedGenericRetarget.IsShared(PathingBfsPool.Target));
    }

    [Fact]
    public void TranspilerMatchesRealGameIl()
    {
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(PathingBfsPool.Target);
        List<CodeInstruction> code = PathingBfsPool.Transpiler(original).ToList();
        Assert.Equal(7, code.Count);
        Assert.Equal(OpCodes.Ldarg_0, code[0].opcode);
        Assert.Equal(OpCodes.Ldarg_1, code[1].opcode);
        Assert.Equal(OpCodes.Ldarg_2, code[2].opcode);
        Assert.Equal(OpCodes.Ldarg_3, code[3].opcode);
        Assert.Equal(OpCodes.Ldarg_S, code[4].opcode);
        Assert.Equal(OpCodes.Call, code[5].opcode);
        var helper = Assert.IsAssignableFrom<MethodInfo>(code[5].operand);
        Assert.Equal(typeof(PathingBfsPool), helper.DeclaringType);
        Assert.Equal(nameof(PathingBfsPool.BreadthFirstPassabilitySearch), helper.Name);
        Assert.Equal(OpCodes.Ret, code[6].opcode);
    }

    [Fact]
    public void TranspilerRejectsChangedIl()
    {
        List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(PathingBfsPool.Target);
        code.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => PathingBfsPool.Transpiler(code).ToList());
    }

    [Fact]
    public void DifferentialMatchesVanillaOnCostsMultiCellSeedsMaxDepthAndAllowCellTrace()
    {
        var bounds = new IntRect(-2, -1, 7, 6);
        PathManager pm = MakePathManager(bounds, out Fast3DArray<float> costs);

        // Carve open corridors, one-way links, walls (PositiveInfinity), and non-standard float costs (NaN, -Inf).
        for (int gx = bounds.Left; gx < bounds.Right; gx++)
        {
            for (int gy = bounds.Top; gy < bounds.Bottom; gy++)
            {
                if (gx > bounds.Left) SetCost(costs, bounds, gx, gy, 1, 1f);
                if (gx < bounds.Right - 1) SetCost(costs, bounds, gx, gy, 2, 1f);
                if (gy > bounds.Top) SetCost(costs, bounds, gx, gy, 0, 1f);
                if (gy < bounds.Bottom - 1) SetCost(costs, bounds, gx, gy, 3, 1f);
            }
        }

        // Put a PositiveInfinity wall barrier with one gap and a one-way passage.
        SetCost(costs, bounds, 0, 0, 2, float.PositiveInfinity);
        SetCost(costs, bounds, 1, 0, 1, float.PositiveInfinity);
        SetCost(costs, bounds, 0, 1, 3, float.PositiveInfinity);
        SetCost(costs, bounds, 1, 1, 0, float.PositiveInfinity);
        // NaN and NegativeInfinity are NOT PositiveInfinity, so vanilla treats them as passable.
        SetCost(costs, bounds, 2, 1, 2, float.NaN);
        SetCost(costs, bounds, 2, 1, 3, float.NegativeInfinity);

        // Block specific cells via allowCell (including a cell reachable from multiple parents so rejected re-checks are exercised).
        var blocked = new HashSet<IntVector2> { new(1, 2), new(3, 1), new(-1, 3) };

        (IntRect Origin, int MaxDepth, bool UseFilter)[] cases =
        [
            (new IntRect(0, 0, 1, 1), -1, true),
            (new IntRect(0, 0, 1, 1), 0, true),
            (new IntRect(0, 0, 1, 1), 1, true),
            (new IntRect(0, 0, 1, 1), 3, true),
            (new IntRect(0, 0, 1, 1), int.MaxValue, true),
            (new IntRect(-1, 0, 3, 2), 0, true),
            (new IntRect(-1, 0, 3, 2), 2, true),
            (new IntRect(-1, 0, 3, 2), int.MaxValue, false),
            (new IntRect(0, 0, 0, 2), 5, true),
            (new IntRect(0, 0, 2, 0), 5, true),
        ];

        var vanillaResults = new List<(List<(IntVector2 Cell, int Distance)> Items, List<IntVector2> Trace)>();
        foreach ((IntRect origin, int maxDepth, bool useFilter) in cases)
        {
            var trace = new List<IntVector2>();
            Predicate<IntVector2>? filter = useFilter
                ? c =>
                {
                    trace.Add(c);
                    return !blocked.Contains(c);
                }
            : null;
            vanillaResults.Add((pm.BreadthFirstPassabilitySearch(origin, maxDepth, filter).ToList(), trace));
        }

        // Also capture vanilla IntVector2 overload result.
        var vanillaSingleTrace = new List<IntVector2>();
        List<(IntVector2 Cell, int Distance)> vanillaSingle = pm.BreadthFirstPassabilitySearch(
            new IntVector2(1, 1),
            4,
            c =>
            {
                vanillaSingleTrace.Add(c);
                return !blocked.Contains(c);
            }).ToList();

        WithPatch(() =>
        {
            for (int i = 0; i < cases.Length; i++)
            {
                (IntRect origin, int maxDepth, bool useFilter) = cases[i];
                var trace = new List<IntVector2>();
                Predicate<IntVector2>? filter = useFilter
                    ? c =>
                    {
                        trace.Add(c);
                        return !blocked.Contains(c);
                    }
                : null;
                List<(IntVector2 Cell, int Distance)> patched = pm.BreadthFirstPassabilitySearch(origin, maxDepth, filter).ToList();
                Assert.Equal(vanillaResults[i].Items, patched);
                Assert.Equal(vanillaResults[i].Trace, trace);
            }

            // Re-enumerating the same IEnumerable twice produces identical results.
            IEnumerable<(IntVector2 Cell, int Distance)> reusable = pm.BreadthFirstPassabilitySearch(new IntRect(-1, 0, 2, 2), 2);
            // ReSharper disable PossibleMultipleEnumeration
            Assert.Equal(reusable.ToList(), reusable.ToList());
            // ReSharper restore PossibleMultipleEnumeration

            // IntVector2 overload delegates through the patched IntRect overload.
            var patchedSingleTrace = new List<IntVector2>();
            List<(IntVector2 Cell, int Distance)> patchedSingle = pm.BreadthFirstPassabilitySearch(
                new IntVector2(1, 1),
                4,
                c =>
                {
                    patchedSingleTrace.Add(c);
                    return !blocked.Contains(c);
                }).ToList();
            Assert.Equal(vanillaSingle, patchedSingle);
            Assert.Equal(vanillaSingleTrace, patchedSingleTrace);
        });
    }

    [Fact]
    public void DifferentialMatchesVanillaWithPassabilityOverrideAndDoorChecks()
    {
        var bounds = new IntRect(0, 0, 6, 6);
        PathManager pm = MakePathManagerWithShip(bounds, out Fast3DArray<float> costs, out Ship ship, out Dictionary<IntVector2, Part> partsByCell, out Dictionary<DoorLocation, Door> doors);

        // Open _baseCosts everywhere inside bounds (non-origin cells expand via _baseCosts).
        for (int gx = bounds.Left; gx < bounds.Right; gx++)
        {
            for (int gy = bounds.Top; gy < bounds.Bottom; gy++)
            {
                if (gx > bounds.Left) SetCost(costs, bounds, gx, gy, 1, 1f);
                if (gx < bounds.Right - 1) SetCost(costs, bounds, gx, gy, 2, 1f);
                if (gy > bounds.Top) SetCost(costs, bounds, gx, gy, 0, 1f);
                if (gy < bounds.Bottom - 1) SetCost(costs, bounds, gx, gy, 3, 1f);
            }
        }

        // Override origin type: unwalled internal part.
        PartRules overrideRules = MakePartRules(isWalled: false, isExternal: false);
        PartRules unwalledInternal = MakePartRules(isWalled: false, isExternal: false);
        PartRules walledInternal = MakePartRules(isWalled: true, isExternal: false);
        PartRules unwalledExternal = MakePartRules(isWalled: false, isExternal: true);

        // Place parts around a 2x1 origin at (2,2)-(3,2):
        // Left of (2,2) -> (1,2): unwalled internal -> passable
        // Up of (2,2) -> (2,1): walled internal WITHOUT door -> blocked
        // Down of (2,2) -> (2,3): walled internal WITH door -> passable
        // Right of (3,2) -> (4,2): unwalled external -> walled against internal override (no door) -> blocked
        // Up of (3,2) -> (3,1): null (no part) -> blocked
        // Down of (3,2) -> (3,3): unwalled internal -> passable
        // Origin cells themselves have parts too.
        AddPart(ship, partsByCell, new IntVector2(2, 2), unwalledInternal);
        AddPart(ship, partsByCell, new IntVector2(3, 2), unwalledInternal);
        AddPart(ship, partsByCell, new IntVector2(1, 2), unwalledInternal);
        AddPart(ship, partsByCell, new IntVector2(2, 1), walledInternal);
        AddPart(ship, partsByCell, new IntVector2(2, 3), walledInternal);
        AddPart(ship, partsByCell, new IntVector2(4, 2), unwalledExternal);
        AddPart(ship, partsByCell, new IntVector2(3, 3), unwalledInternal);

        // Add a horizontal door between (2,2) and (2,3) -> DoorLocation((2,3), Horizontal).
        doors[new DoorLocation(new IntVector2(2, 3), DoorOrientation.Horizontal)] = Shell<Door>();

        var origin = new IntRect(2, 2, 2, 1);
        var blocked = new HashSet<IntVector2> { new(0, 2) };

        var vanillaTrace = new List<IntVector2>();
        List<(IntVector2 Cell, int Distance)> vanilla = pm.BreadthFirstPassabilitySearch(
            origin,
            2,
            c =>
            {
                vanillaTrace.Add(c);
                return !blocked.Contains(c);
            },
            overrideRules).ToList();

        // Sanity check: override really controlled origin expansion (blocked (2,1), (4,2), (3,1); allowed (1,2), (2,3), (3,3)).
        Assert.Contains((new IntVector2(1, 2), 1), vanilla);
        Assert.Contains((new IntVector2(2, 3), 1), vanilla);
        Assert.Contains((new IntVector2(3, 3), 1), vanilla);
        Assert.DoesNotContain((new IntVector2(2, 1), 1), vanilla);
        Assert.DoesNotContain((new IntVector2(4, 2), 1), vanilla);
        Assert.DoesNotContain((new IntVector2(3, 1), 1), vanilla);

        WithPatch(() =>
        {
            var patchedTrace = new List<IntVector2>();
            List<(IntVector2 Cell, int Distance)> patched = pm.BreadthFirstPassabilitySearch(
                origin,
                2,
                c =>
                {
                    patchedTrace.Add(c);
                    return !blocked.Contains(c);
                },
                overrideRules).ToList();

            Assert.Equal(vanilla, patched);
            Assert.Equal(vanillaTrace, patchedTrace);
        });
    }

    [Fact]
    public void FourWaySnapshotsMatchVanillaWhenAllowCellMutatesGridOrParts()
    {
        var bounds = new IntRect(0, 0, 5, 5);
        PathManager pm = MakePathManagerWithShip(bounds, out Fast3DArray<float> costs, out Ship ship, out Dictionary<IntVector2, Part> partsByCell, out _);
        PartRules open = MakePartRules(isWalled: false, isExternal: false);

        // 1. Base-costs 4-way snapshot: mutating Left/Right/Down costs while allowCell runs for Up must not hide them.
        List<(IntVector2 Cell, int Distance)> RunCostSnapshot()
        {
            Array.Fill(costs.InternalArray, float.PositiveInfinity);
            SetCost(costs, bounds, 2, 2, 0, 1f);
            SetCost(costs, bounds, 2, 2, 1, 1f);
            SetCost(costs, bounds, 2, 2, 2, 1f);
            SetCost(costs, bounds, 2, 2, 3, 1f);
            return pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 1, 1), 1, c =>
            {
                if (c == new IntVector2(2, 1))
                {
                    SetCost(costs, bounds, 2, 2, 1, float.PositiveInfinity);
                    SetCost(costs, bounds, 2, 2, 2, float.PositiveInfinity);
                    SetCost(costs, bounds, 2, 2, 3, float.PositiveInfinity);
                }
                return true;
            }).ToList();
        }

        // 2. Override 4-physical-lookups-first snapshot: removing Right/Up/Down parts while allowCell runs for Left must not hide them.
        List<(IntVector2 Cell, int Distance)> RunOverrideSnapshot()
        {
            Array.Fill(costs.InternalArray, float.PositiveInfinity);
            partsByCell.Clear();
            AddPart(ship, partsByCell, new IntVector2(2, 2), open);
            AddPart(ship, partsByCell, new IntVector2(1, 2), open);
            AddPart(ship, partsByCell, new IntVector2(3, 2), open);
            AddPart(ship, partsByCell, new IntVector2(2, 1), open);
            AddPart(ship, partsByCell, new IntVector2(2, 3), open);
            return pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 1, 1), 1, c =>
            {
                if (c == new IntVector2(1, 2))
                {
                    partsByCell.Remove(new IntVector2(3, 2));
                    partsByCell.Remove(new IntVector2(2, 1));
                    partsByCell.Remove(new IntVector2(2, 3));
                }
                return true;
            }, open).ToList();
        }

        List<(IntVector2 Cell, int Distance)> vanillaCost = RunCostSnapshot();
        List<(IntVector2 Cell, int Distance)> vanillaOverride = RunOverrideSnapshot();
        Assert.Equal(5, vanillaCost.Count);
        Assert.Equal(5, vanillaOverride.Count);

        WithPatch(() =>
        {
            Assert.Equal(vanillaCost, RunCostSnapshot());
            Assert.Equal(vanillaOverride, RunOverrideSnapshot());
        });
    }

    [Fact]
    public void YieldBeforeExpansionSemanticsMatchVanillaWhenGridMutatesMidIteration()
    {
        var bounds = new IntRect(0, 0, 4, 4);
        PathManager pm = MakePathManager(bounds, out Fast3DArray<float> costs);
        for (int gx = 0; gx < 4; gx++)
        {
            for (int gy = 0; gy < 4; gy++)
            {
                if (gx > 0) SetCost(costs, bounds, gx, gy, 1, 1f);
                if (gx < 3) SetCost(costs, bounds, gx, gy, 2, 1f);
                if (gy > 0) SetCost(costs, bounds, gx, gy, 0, 1f);
                if (gy < 3) SetCost(costs, bounds, gx, gy, 3, 1f);
            }
        }

        List<(IntVector2 Cell, int Distance)> Run()
        {
            // Restore cost before run, then block Right from (1,1) right when (1,1) is yielded.
            SetCost(costs, bounds, 1, 1, 2, 1f);
            var seen = new List<(IntVector2 Cell, int Distance)>();
            foreach ((IntVector2 Cell, int Distance) item in pm.BreadthFirstPassabilitySearch(new IntRect(1, 1, 1, 1), 1))
            {
                seen.Add(item);
                if (item.Cell == new IntVector2(1, 1))
                {
                    SetCost(costs, bounds, 1, 1, 2, float.PositiveInfinity);
                }
            }
            return seen;
        }

        List<(IntVector2 Cell, int Distance)> vanilla = Run();
        Assert.DoesNotContain((new IntVector2(2, 1), 1), vanilla);

        WithPatch(() =>
        {
            List<(IntVector2 Cell, int Distance)> patched = Run();
            Assert.Equal(vanilla, patched);
        });
    }

    [Fact]
    public void EarlyBreakAndExceptionsReturnPooledCollectionsCleanly()
    {
        var bounds = new IntRect(0, 0, 6, 6);
        PathManager pm = MakePathManager(bounds, out Fast3DArray<float> costs);
        for (int gx = 0; gx < 6; gx++)
        {
            for (int gy = 0; gy < 6; gy++)
            {
                if (gx > 0) SetCost(costs, bounds, gx, gy, 1, 1f);
                if (gx < 5) SetCost(costs, bounds, gx, gy, 2, 1f);
                if (gy > 0) SetCost(costs, bounds, gx, gy, 0, 1f);
                if (gy < 5) SetCost(costs, bounds, gx, gy, 3, 1f);
            }
        }

        WithPatch(() =>
        {
            // Warm pools so at least 1 TempHashSet and 2 TempQueues are pooled.
            _ = pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 1, 1), 3).ToList();

            int hashBefore = ObjectPool<TempHashSet<IntVector2>>.s_pool.Count;
            int queueBefore = ObjectPool<TempQueue<IntVector2>>.s_pool.Count;
            Assert.True(hashBefore >= 1);
            Assert.True(queueBefore >= 2);

            // 1. Mid-enumeration holds 1 hashset + 2 queues; Dispose() on early break returns all three cleanly.
            using (IEnumerator<(IntVector2 Cell, int Distance)> en = pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 1, 1), 4).GetEnumerator())
            {
                Assert.True(en.MoveNext());
                Assert.Equal(hashBefore - 1, ObjectPool<TempHashSet<IntVector2>>.s_pool.Count);
                Assert.Equal(queueBefore - 2, ObjectPool<TempQueue<IntVector2>>.s_pool.Count);
            }
            Assert.Equal(hashBefore, ObjectPool<TempHashSet<IntVector2>>.s_pool.Count);
            Assert.Equal(queueBefore, ObjectPool<TempQueue<IntVector2>>.s_pool.Count);

            // 2. Foreach early break after 2 items returns all three.
            int taken = 0;
            foreach ((IntVector2, int) _ in pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 2, 2), 4))
            {
                if (++taken == 2)
                {
                    break;
                }
            }
            Assert.Equal(hashBefore, ObjectPool<TempHashSet<IntVector2>>.s_pool.Count);
            Assert.Equal(queueBefore, ObjectPool<TempQueue<IntVector2>>.s_pool.Count);

            // 3. Exception thrown in caller loop body still returns all three.
            Assert.Throws<InvalidOperationException>(() =>
            {
                foreach ((IntVector2, int) _ in pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 1, 1), 4))
                {
                    throw new InvalidOperationException("caller abort");
                }
            });
            Assert.Equal(hashBefore, ObjectPool<TempHashSet<IntVector2>>.s_pool.Count);
            Assert.Equal(queueBefore, ObjectPool<TempQueue<IntVector2>>.s_pool.Count);

            // 4. Exception thrown inside allowCell predicate still returns all three.
            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = pm.BreadthFirstPassabilitySearch(new IntRect(2, 2, 1, 1), 4, _ => throw new InvalidOperationException("predicate abort")).ToList();
            });
            Assert.Equal(hashBefore, ObjectPool<TempHashSet<IntVector2>>.s_pool.Count);
            Assert.Equal(queueBefore, ObjectPool<TempQueue<IntVector2>>.s_pool.Count);

            // 5. Recycled instances are cleared before reuse.
            using TempHashSet<IntVector2> h = TempHashSet<IntVector2>.Alloc();
            using TempQueue<IntVector2> q1 = TempQueue<IntVector2>.Alloc();
            using TempQueue<IntVector2> q2 = TempQueue<IntVector2>.Alloc();
            Assert.Empty(h);
            Assert.Empty(q1);
            Assert.Empty(q2);
        });
    }

    [Fact]
    public void RepeatedSearchesSignificantlyReduceAllocations()
    {
        const int size = 12;
        var bounds = new IntRect(0, 0, size, size);
        PathManager pm = MakePathManager(bounds, out Fast3DArray<float> costs);
        for (int gx = 0; gx < size; gx++)
        {
            for (int gy = 0; gy < size; gy++)
            {
                if (gx > 0) SetCost(costs, bounds, gx, gy, 1, 1f);
                if (gx < size - 1) SetCost(costs, bounds, gx, gy, 2, 1f);
                if (gy > 0) SetCost(costs, bounds, gx, gy, 0, 1f);
                if (gy < size - 1) SetCost(costs, bounds, gx, gy, 3, 1f);
            }
        }

        int RunBatch()
        {
            int count = 0;
            for (int r = 0; r < 50; r++)
            {
                foreach ((IntVector2 Cell, int Distance) item in pm.BreadthFirstPassabilitySearch(new IntRect(5, 5, 2, 2), 6))
                {
                    count += item.Distance;
                }
            }
            return count;
        }

        // Warm JIT then measure vanilla.
        int vanillaCheck = RunBatch();
        long vanillaBefore = GC.GetAllocatedBytesForCurrentThread();
        int vanillaTotal = RunBatch();
        long vanillaBytes = GC.GetAllocatedBytesForCurrentThread() - vanillaBefore;
        Assert.Equal(vanillaCheck, vanillaTotal);

        long patchedBytes = 0;
        int patchedTotal = 0;
        WithPatch(() =>
        {
            // Warm JIT and TempHashSet/TempQueue pools.
            _ = RunBatch();
            long before = GC.GetAllocatedBytesForCurrentThread();
            patchedTotal = RunBatch();
            patchedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        });

        Assert.Equal(vanillaTotal, patchedTotal);
        // Vanilla allocates HashSet + 2 Queues + IntRect enumerator + ~100 GetAdjacentPassableCells iterators per call;
        // patched allocates only the single outer iterator state machine per call (>95% reduction).
        Assert.True(
            patchedBytes * 10 < vanillaBytes,
            $"Expected >10x allocation reduction, got patched={patchedBytes} B vs vanilla={vanillaBytes} B");
    }

    private static void WithPatch(Action action)
    {
        var harmony = new Harmony(TestId);
        try
        {
            harmony.Patch(
                PathingBfsPool.Target,
                transpiler: new HarmonyMethod(typeof(PathingBfsPool), nameof(PathingBfsPool.Transpiler)));
            foreach (MethodBase inliner in Patcher.FindR2RInliners(PathingBfsPool.Target))
            {
                harmony.Patch(inliner, transpiler: new HarmonyMethod(typeof(Patcher), nameof(Patcher.Rejit)));
            }
            action();
        }
        finally
        {
            harmony.UnpatchAll(TestId);
        }
    }

    private static PathManager MakePathManager(IntRect bounds, out Fast3DArray<float> costs)
    {
        var pm = Shell<PathManager>();
        costs = new Fast3DArray<float>(4, bounds.Width, bounds.Height);
        Array.Fill(costs.InternalArray, float.PositiveInfinity);
        pm._bounds = bounds;
        pm._baseCosts = costs;
        return pm;
    }

    private static PathManager MakePathManagerWithShip(
        IntRect bounds,
        out Fast3DArray<float> costs,
        out Ship ship,
        out Dictionary<IntVector2, Part> partsByCell,
        out Dictionary<DoorLocation, Door> doors)
    {
        PathManager pm = MakePathManager(bounds, out costs);
        ship = Shell<Ship>();
        var partsMgr = Shell<PartsManager>();
        partsByCell = new Dictionary<IntVector2, Part>();
        SetField(partsMgr, "_partsByCell", partsByCell);
        var doorsMgr = Shell<DoorsManager>();
        doors = new Dictionary<DoorLocation, Door>();
        SetField(doorsMgr, "_doors", doors);
        SetBacking(ship, nameof(Ship.Parts), partsMgr);
        SetBacking(ship, nameof(Ship.Doors), doorsMgr);
        SetBacking(pm, nameof(SimpleShipComponent.Ship), ship);
        return pm;
    }

    private static PartRules MakePartRules(bool isWalled, bool isExternal)
    {
        var rules = Shell<PartRules>();
        rules.Size = new IntVector2(1, 1);
        rules.IsWalled = isWalled;
        rules.IsExternal = isExternal;
        return rules;
    }

    private static void AddPart(Ship ship, Dictionary<IntVector2, Part> partsByCell, IntVector2 cell, PartRules rules)
    {
        var part = Shell<Part>();
        SetField(part, "p_ship", ship);
        SetBacking(part, nameof(CommonBasePart.Rules), rules);
        SetBacking(part, nameof(CommonBasePart.Location), cell);
        SetField(part, "_rotFlip", 0);
        partsByCell[cell] = part;
    }

    private static void SetCost(Fast3DArray<float> costs, IntRect bounds, int gx, int gy, int dir, float value) =>
        costs[dir, gx - bounds.X, gy - bounds.Y] = value;

    private static T Shell<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField(object target, string fieldName, object? value)
    {
        for (Type? t = target.GetType(); t != null; t = t.BaseType)
        {
            FieldInfo? f = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null)
            {
                f.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().FullName, fieldName);
    }

    private static void SetBacking(object target, string propName, object? value) =>
        SetField(target, $"<{propName}>k__BackingField", value);
}
