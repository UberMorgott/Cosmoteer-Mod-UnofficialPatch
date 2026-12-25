using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Ships.Parts;
using Halfling.Geometry;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

/// <summary>Runs alone: captures unpatched vanilla contiguity before patching shared-generic <c>CommonBaseContiguityManager&lt;Part&gt;</c>.</summary>
[CollectionDefinition(nameof(ContiguityAllocTests), DisableParallelization = true)]
public sealed class ContiguityAllocSerial;

[Collection(nameof(ContiguityAllocTests))]
public sealed class ContiguityAllocTests
{
    private const string TestId = "morgott.unofficialpatch.tests.contiguityalloc";

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(ContiguityAlloc.IsRequested("0"));
        Assert.True(ContiguityAlloc.IsRequested(null));
        Assert.True(ContiguityAlloc.IsRequested("1"));
        Assert.Equal(6, ContiguityAlloc.Patches.Length);
    }

    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        Assert.Equal(3, ContiguityAlloc.UpdateContiguityHook.Transpiler(PatchProcessor.GetOriginalInstructions(ContiguityAlloc.UpdateContiguityTarget)).Count());
        Assert.Equal(4, ContiguityAlloc.OnPartRemovingHook.Transpiler(PatchProcessor.GetOriginalInstructions(ContiguityAlloc.OnPartRemovingTarget)).Count());
        Assert.Equal(4, ContiguityAlloc.WillRemainHook.Transpiler(PatchProcessor.GetOriginalInstructions(ContiguityAlloc.WillRemainTarget)).Count());
        Assert.Equal(4, ContiguityAlloc.RefreshUnderlyingHook.Transpiler(PatchProcessor.GetOriginalInstructions(ContiguityAlloc.RefreshUnderlyingTarget)).Count());
        Assert.Equal(4, ContiguityAlloc.BoundPointsHook.Transpiler(PatchProcessor.GetOriginalInstructions(ContiguityAlloc.BoundPointsTarget)).Count());

        List<CodeInstruction> splitOrig = PatchProcessor.GetOriginalInstructions(ContiguityAlloc.SplitIntoNewShipsTarget);
        List<CodeInstruction> splitCode = ContiguityAlloc.SplitDoorsHook.Transpiler(PatchProcessor.GetOriginalInstructions(ContiguityAlloc.SplitIntoNewShipsTarget)).ToList();
        Assert.Equal(splitOrig.Count, splitCode.Count);
        int replaced = splitCode.Count(ci => ci.Calls(AccessTools.Method(typeof(ContiguityAlloc), nameof(ContiguityAlloc.AddPartDoors))));
        Assert.Equal(1, replaced);

        Assert.True(SharedGenericRetarget.IsShared(ContiguityAlloc.UpdateContiguityTarget));
        Assert.True(SharedGenericRetarget.IsShared(ContiguityAlloc.OnPartRemovingTarget));
        Assert.True(SharedGenericRetarget.IsShared(ContiguityAlloc.WillRemainTarget));
        Assert.False(SharedGenericRetarget.IsShared(ContiguityAlloc.RefreshUnderlyingTarget));
        Assert.False(SharedGenericRetarget.IsShared(ContiguityAlloc.SplitIntoNewShipsTarget));
        Assert.False(SharedGenericRetarget.IsShared(ContiguityAlloc.BoundPointsTarget));
    }

    [Fact]
    public void TranspilersRejectChangedIl()
    {
        static List<CodeInstruction> Mutated(MethodBase target)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            return code;
        }

        Assert.Throws<InvalidOperationException>(() => ContiguityAlloc.UpdateContiguityHook.Transpiler(Mutated(ContiguityAlloc.UpdateContiguityTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => ContiguityAlloc.OnPartRemovingHook.Transpiler(Mutated(ContiguityAlloc.OnPartRemovingTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => ContiguityAlloc.WillRemainHook.Transpiler(Mutated(ContiguityAlloc.WillRemainTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => ContiguityAlloc.RefreshUnderlyingHook.Transpiler(Mutated(ContiguityAlloc.RefreshUnderlyingTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => ContiguityAlloc.SplitDoorsHook.Transpiler(Mutated(ContiguityAlloc.SplitIntoNewShipsTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => ContiguityAlloc.BoundPointsHook.Transpiler(Mutated(ContiguityAlloc.BoundPointsTarget)).ToList());
    }

    /// <summary>AdjacentCellsEnumerator emits the exact same (Cell, Adjacency) sequence as vanilla for all 256 flag combinations.</summary>
    [Fact]
    public void AdjacentCellsEnumeratorMatchesVanillaExhaustively()
    {
        IntRect[] rects = [new(0, 0, 0, 0), new(0, 0, 1, 1), new(-5, -3, 4, 2), new(10, -7, 1, 5)];
        foreach (IntRect rect in rects)
        {
            for (int mask = 0; mask < 256; mask++)
            {
                var flags = (AdjacencyFlags)mask;
                List<(IntVector2, AdjacencyFlags)> vanilla = rect.GetAdjacentCellsWithAdjacency(flags).ToList();
                var ours = new List<(IntVector2, AdjacencyFlags)>();
                foreach ((IntVector2 cell, AdjacencyFlags adj) in new ContiguityAlloc.AdjacentCellsEnumerator(rect, flags))
                {
                    ours.Add((cell, adj));
                }
                Assert.Equal(vanilla, ours);
            }
        }
    }

    [Fact]
    public void AddPartDoorsMatchesVanillaOrder()
    {
        var ship = Shell<Ship>();
        var doorsMgr = Shell<DoorsManager>();
        var doorMap = new Dictionary<DoorLocation, Door>();
        SetField(doorsMgr, "_doors", doorMap);
        SetBacking(ship, nameof(Ship.Doors), doorsMgr);

        var rules = Shell<PartRules>();
        rules.Size = new IntVector2(3, 2);
        var part = Shell<Part>();
        SetField(part, "p_ship", ship);
        SetBacking(part, nameof(CommonBasePart.Rules), rules);
        SetBacking(part, nameof(CommonBasePart.Location), new IntVector2(-2, 4));
        SetField(part, "_rotFlip", 0);

        // Populate a subset of border locations (some horizontal, some vertical, some missing).
        IntRect rect = part.Rect;
        DoorLocation[] allLocs = DoorsManager.GetAllDoorLocationsFor(rect).ToArray();
        for (int i = 0; i < allLocs.Length; i += 2)
        {
            doorMap[allLocs[i]] = Shell<Door>();
        }

        List<Door> vanilla = part.GetDoors().ToList();
        var ours = new List<Door>();
        ContiguityAlloc.AddPartDoors(ours, part);
        Assert.NotEmpty(vanilla);
        Assert.Equal(vanilla, ours);
    }

    /// <summary>Circle.BoundPoints matches vanilla bit-for-bit across random clouds, edge cases, and custom epsilons.</summary>
    [Fact]
    public void BoundPointsMatchesVanillaBitForBit()
    {
        Assert.Throws<ArgumentNullException>(() => ContiguityAlloc.BoundPoints(null!, 0.0001f));
        Assert.Null(ContiguityAlloc.BoundPoints([], 0.0001f));

        static (int, int, int)? Bits(Circle? c) => c is { } v
            ? (BitConverter.SingleToInt32Bits(v.Center.X), BitConverter.SingleToInt32Bits(v.Center.Y), BitConverter.SingleToInt32Bits(v.Radius))
            : null;

        // Edge cases: 1 point, 2 points, collinear, duplicates, large negative coords.
        Vector2[][] edgeCases =
        [
            [new(3f, -7f)],
            [new(0f, 0f), new(10f, 0f)],
            [new(0f, 0f), new(5f, 5f), new(10f, 10f), new(15f, 15f)],
            [new(1f, 2f), new(1f, 2f), new(1f, 2f)],
            [new(-5000f, 2500f), new(3000f, -4000f), new(1234.5f, 6789.25f), new(-100f, -200f)],
        ];
        foreach (Vector2[] pts in edgeCases)
        {
            Assert.Equal(Bits(Circle.BoundPoints(pts, 0.0001f)), Bits(ContiguityAlloc.BoundPoints(pts, 0.0001f)));
            Assert.Equal(Bits(Circle.BoundPoints(pts, 0f)), Bits(ContiguityAlloc.BoundPoints(pts, 0f)));
        }

        // 200 randomized point clouds (integer hull-like + float clouds) with multiple epsilons.
        for (int seed = 0; seed < 200; seed++)
        {
            var rng = new Random(seed * 997 + 13);
            int n = 3 + rng.Next(45);
            var pts = new List<Vector2>(n);
            bool intCoords = (seed & 1) == 0;
            for (int i = 0; i < n; i++)
            {
                float x = intCoords ? rng.Next(-200, 201) : (float)(rng.NextDouble() * 400.0 - 200.0);
                float y = intCoords ? rng.Next(-200, 201) : (float)(rng.NextDouble() * 400.0 - 200.0);
                pts.Add(new Vector2(x, y));
            }
            float eps = seed % 5 == 0 ? 1e-3f : 0.0001f;
            Circle? vanilla = Circle.BoundPoints(pts, eps);
            Circle? fast = ContiguityAlloc.BoundPoints(pts, eps);
            Assert.Equal(Bits(vanilla), Bits(fast));
        }
    }

    /// <summary>
    /// Shared generic contiguity patches work cleanly for BOTH StructureContiguityManager (Part) and
    /// BlueprintContiguityManager (BlueprintPart) with multi-island splits and removals.
    /// </summary>
    [Fact]
    public void SharedGenericContiguityMatchesVanillaForPartAndBlueprint()
    {
        // Clear any stale empty detour if an earlier test called raw Harmony.UnpatchAll without Patcher.RollBack.
        _ = SharedGenericRetarget.RestoreIfUnpatched(ContiguityAlloc.UpdateContiguityTarget);
        _ = SharedGenericRetarget.RestoreIfUnpatched(ContiguityAlloc.OnPartRemovingTarget);

        var harmony = new Harmony(TestId);
        try
        {
            (bool Contiguous, int Origin, bool[] PerPart) vanillaParts = RunContiguityScenario<StructureContiguityManager, PartsManager, Part>();
            (bool Contiguous, int Origin, bool[] PerPart) vanillaBlueprints = RunContiguityScenario<BlueprintContiguityManager, BlueprintPartsManager, BlueprintPart>();
            Assert.False(vanillaParts.Contiguous);
            Assert.Equal(vanillaParts.Contiguous, vanillaBlueprints.Contiguous);
            Assert.Equal(vanillaParts.Origin, vanillaBlueprints.Origin);
            Assert.Equal(vanillaParts.PerPart, vanillaBlueprints.PerPart);

            harmony.Patch(ContiguityAlloc.UpdateContiguityTarget, transpiler: new HarmonyMethod(typeof(ContiguityAlloc.UpdateContiguityHook), nameof(ContiguityAlloc.UpdateContiguityHook.Transpiler)));
            harmony.Patch(ContiguityAlloc.OnPartRemovingTarget, transpiler: new HarmonyMethod(typeof(ContiguityAlloc.OnPartRemovingHook), nameof(ContiguityAlloc.OnPartRemovingHook.Transpiler)));

            (bool Contiguous, int Origin, bool[] PerPart) patchedParts = RunContiguityScenario<StructureContiguityManager, PartsManager, Part>();
            (bool Contiguous, int Origin, bool[] PerPart) patchedBlueprints = RunContiguityScenario<BlueprintContiguityManager, BlueprintPartsManager, BlueprintPart>();

            Assert.Equal(vanillaParts.Contiguous, patchedParts.Contiguous);
            Assert.Equal(vanillaParts.Origin, patchedParts.Origin);
            Assert.Equal(vanillaParts.PerPart, patchedParts.PerPart);

            Assert.Equal(vanillaParts.Contiguous, patchedBlueprints.Contiguous);
            Assert.Equal(vanillaParts.Origin, patchedBlueprints.Origin);
            Assert.Equal(vanillaParts.PerPart, patchedBlueprints.PerPart);
        }
        finally
        {
            harmony.UnpatchAll(TestId);
            _ = SharedGenericRetarget.RestoreIfUnpatched(ContiguityAlloc.UpdateContiguityTarget);
            _ = SharedGenericRetarget.RestoreIfUnpatched(ContiguityAlloc.OnPartRemovingTarget);
        }

        // Post-unpatch true vanilla execution for both Part and BlueprintPart.
        (bool Contiguous, int Origin, bool[] PerPart) restoredParts = RunContiguityScenario<StructureContiguityManager, PartsManager, Part>();
        (bool Contiguous, int Origin, bool[] PerPart) restoredBlueprints = RunContiguityScenario<BlueprintContiguityManager, BlueprintPartsManager, BlueprintPart>();
        Assert.False(restoredParts.Contiguous);
        Assert.Equal(restoredParts.Contiguous, restoredBlueprints.Contiguous);
        Assert.Equal(restoredParts.Origin, restoredBlueprints.Origin);
        Assert.Equal(restoredParts.PerPart, restoredBlueprints.PerPart);
    }

    /// <summary>Builds a 20x1 bridge of parts, updates contiguity (triggers set combining + adjacency), then removes middle part to split into 2 islands.</summary>
    private static (bool Contiguous, int Origin, bool[] PerPart) RunContiguityScenario<TContiguity, TPartsMgr, TPart>()
        where TContiguity : CommonBaseContiguityManager<TPart>
        where TPartsMgr : CommonBasePartsManager<TPart>
        where TPart : CommonBasePart
    {
        var partsMgr = Shell<TPartsMgr>();
        var cells = new Dictionary<IntVector2, TPart>();
        var ordered = new List<TPart>();
        SetField(partsMgr, "_partsByCell", cells);
        SetField(partsMgr, "_orderedParts", ordered);

        var cm = Shell<TContiguity>();
        if (typeof(TContiguity) == typeof(StructureContiguityManager))
        {
            Type fuFields = typeof(Halfling.Scene2D.SceneComponent).GetNestedType("FixedUpdateFields", BindingFlags.NonPublic | BindingFlags.Public)!;
            SetField(cm, "_fuFields", RuntimeHelpers.GetUninitializedObject(fuFields));
        }
        SetField(cm, "_partsManager", partsMgr);
        SetField(cm, "_partsNeedingSets", new List<TPart>());
        SetField(cm, "_contiguitySets", new List<ContiguousPartsSet<TPart>>());
        SetField(cm, "_setsByPart", new Dictionary<TPart, ContiguousPartsSet<TPart>>());
        SetField(cm, "_checkContiguity", true);

        var rules = Shell<PartRules>();
        rules.Size = new IntVector2(1, 1);
        rules.AllowedContiguity = AdjacencyFlags.Sides;
        SetField(rules, "_orientedAllowedContiguity", Enumerable.Repeat(AdjacencyFlags.Sides, 8).ToArray());

        var partShip = Shell<Ship>();
        var parts = new List<TPart>();
        for (int x = 0; x < 18; x++)
        {
            var part = Shell<TPart>();
            SetField(part, "p_ship", partShip);
            SetBacking(part, nameof(CommonBasePart.Rules), rules);
            SetBacking(part, nameof(CommonBasePart.Location), new IntVector2(x, 0));
            SetField(part, "_rotFlip", 0);
            parts.Add(part);
            ordered.Add(part);
            cells[new IntVector2(x, 0)] = part;
            cm._partsNeedingSets.Add(part);
        }

        cm.UpdateContiguity();
        Assert.True(cm.IsContiguous);

        // Remove part at x = 6 to split into islands of length 6 and 11.
        TPart removed = parts[6];
        cells.Remove(new IntVector2(6, 0));
        ordered.Remove(removed);
        AccessTools.Method(typeof(CommonBaseContiguityManager<TPart>), "OnPartRemoving").Invoke(cm, [null, new PartRemovalArgs<TPart>(removed)]);
        cm.UpdateContiguity();

        bool[] perPart = parts.Where(p => p != removed).Select(cm.IsPartContiguous).ToArray();
        return (cm.IsContiguous, cm.OriginContiguityNumber, perPart);
    }

    private static T Shell<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField(object target, string name, object? value)
    {
        for (Type? t = target.GetType(); t != null; t = t.BaseType)
        {
            FieldInfo? f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (f != null)
            {
                f.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static void SetBacking(object target, string prop, object? value) =>
        SetField(target, "<" + prop + ">k__BackingField", value);
}
