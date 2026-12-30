using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Data;
using Cosmoteer.Game;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Modes;
using Cosmoteer.Modes.Career;
using Cosmoteer.Ships;
using Cosmoteer.Simulation;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.ObjectBits;
using Halfling.Performance;
using Halfling.Scene2D;
using Halfling.Serialization;
using Halfling.Serialization.Base;
using Halfling.Serialization.Generic;
using Halfling.Serialization.ObjectBits;
using Halfling.Timing;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class ExplorationFastPathTests
{
    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(ExplorationFastPath.IsRequested("0"));
        Assert.True(ExplorationFastPath.IsRequested(null));
        Assert.True(ExplorationFastPath.IsRequested("1"));
        Assert.Equal(ExplorationFastPath.Requested ? 4 : 0, ExplorationFastPath.Patches.Length);
    }

    [Fact]
    public void NativeContractsAndIlPinsValidate()
    {
        ExplorationFastPath.ValidateNative();
        foreach ((MethodBase target, _) in ExplorationFastPath.Targets)
        {
            Assert.False(SharedGenericRetarget.IsShared(target));
            _ = Patcher.FindR2RInliners(target);
        }
    }

    [Fact]
    public void TranspilersMatchPinnedIlAndFailClosedOnMismatch()
    {
        List<CodeInstruction> ctorOrig = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.CtorTarget);
        Assert.Equal(ctorOrig.Count, ExplorationFastPath.CtorHook.Transpiler(ctorOrig).Count());
        List<CodeInstruction> ctorBad = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.CtorTarget);
        ctorBad.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => ExplorationFastPath.CtorHook.Transpiler(ctorBad).ToList());

        List<CodeInstruction> readOrig = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.ReadContentTarget);
        Assert.Equal(readOrig.Count, ExplorationFastPath.ReadContentHook.Transpiler(readOrig).Count());
        List<CodeInstruction> readBad = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.ReadContentTarget);
        readBad.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => ExplorationFastPath.ReadContentHook.Transpiler(readBad).ToList());

        ILGenerator updateGen = PatchProcessor.CreateILGenerator(ExplorationFastPath.UpdateExploredSectorsTarget);
        List<CodeInstruction> updateOrig = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.UpdateExploredSectorsTarget, updateGen);
        List<CodeInstruction> updatePatched = ExplorationFastPath.UpdateExploredSectorsHook.Transpiler(updateOrig, updateGen).ToList();
        Assert.Equal(updateOrig.Count + 6, updatePatched.Count);
        Assert.Contains(updatePatched, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(ExplorationFastPath), Name: nameof(ExplorationFastPath.TrySkipUpdateExploredSectors) });
        int decIdx = updatePatched.FindIndex(ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(ExplorationFastPath), Name: nameof(ExplorationFastPath.OnCellExplored) });
        Assert.True(decIdx >= 2);
        Assert.Equal(OpCodes.Ldarg_0, updatePatched[decIdx - 1].opcode);
        Assert.Equal(OpCodes.Stind_I1, updatePatched[decIdx - 2].opcode);
        List<CodeInstruction> updateBad = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.UpdateExploredSectorsTarget, updateGen);
        updateBad.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => ExplorationFastPath.UpdateExploredSectorsHook.Transpiler(updateBad, updateGen).ToList());

        ILGenerator isUnexpGen = PatchProcessor.CreateILGenerator(ExplorationFastPath.IsUnexploredTarget);
        List<CodeInstruction> isUnexpOrig = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.IsUnexploredTarget, isUnexpGen);
        List<CodeInstruction> isUnexpPatched = ExplorationFastPath.IsUnexploredHook.Transpiler(isUnexpOrig, isUnexpGen).ToList();
        Assert.Equal(isUnexpOrig.Count + 5, isUnexpPatched.Count);
        Assert.Contains(isUnexpPatched, ci => ci.operand is MethodInfo { DeclaringType.Name: nameof(ExplorationFastPath), Name: nameof(ExplorationFastPath.IsAllExplored) });
        List<CodeInstruction> isUnexpBad = PatchProcessor.GetOriginalInstructions(ExplorationFastPath.IsUnexploredTarget, isUnexpGen);
        isUnexpBad.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => ExplorationFastPath.IsUnexploredHook.Transpiler(isUnexpBad, isUnexpGen).ToList());
    }

    [Fact]
    public void IsUnexploredPartialVsFullExploredParityAndFastPath()
    {
        using var scope = new PatchScope();
        Harness h = CreateHarness(minSector: -2, maxSector: 2, sectorSize: 100f);

        // Untracked manager (not in CWT) must fall back to vanilla accurately.
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));
        var centerView = new RotRect(Vector2.Zero, new Vector2(50f, 50f), Direction.Zero);
        Assert.True(h.Manager.IsUnexplored(centerView));

        // Partial grid: mark all true except (0, 0) (world rect [-200..-100, -200..-100]).
        FillGrid(h.Manager._exploredSectors, true);
        h.Manager._exploredSectors[0, 0] = false;
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int partialCount));
        Assert.Equal(1, partialCount);
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));

        var cornerView = new RotRect(new Vector2(-150f, -150f), new Vector2(40f, 40f), Direction.Zero);
        var exploredOnlyView = new RotRect(new Vector2(150f, 150f), new Vector2(40f, 40f), Direction.Zero);
        var outsideView = new RotRect(new Vector2(5000f, 5000f), new Vector2(40f, 40f), Direction.Zero);
        Assert.True(h.Manager.IsUnexplored(cornerView));
        Assert.False(h.Manager.IsUnexplored(exploredOnlyView));
        Assert.False(h.Manager.IsUnexplored(outsideView));

        // 100% explored: UnexploredCount == 0 -> O(1) fast path returns false.
        h.Manager._exploredSectors[0, 0] = true;
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int fullCount));
        Assert.Equal(0, fullCount);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.False(h.Manager.IsUnexplored(cornerView));
        Assert.False(h.Manager.IsUnexplored(centerView));
        Assert.False(h.Manager.IsUnexplored(outsideView));

        // Prove patched IsUnexplored<RotRect> truly took the O(1) early return before vanilla body:
        // with Sim == null, vanilla dereferences base.GameMode and throws NullReferenceException,
        // whereas active fast path returns false immediately without touching GameMode or scanning cells.
        ExplorationManager detachedAllExplored = CreateDetachedManager(minSector: -2, maxSector: 2, sectorSize: 100f, allExplored: true);
        ExplorationFastPath.Recount(detachedAllExplored);
        Assert.False(detachedAllExplored.IsUnexplored(centerView));
        ExplorationFastPath.Disable();
        Assert.Throws<NullReferenceException>(() => detachedAllExplored.IsUnexplored(centerView));
        Assert.True(ExplorationFastPath.InitializeInstalled());

        // Replacing _exploredSectors behind the scenes invalidates fast path and falls back to vanilla.
        h.Manager._exploredSectors = new Fast2DArray<bool>(5, 5); // all false, different array instance
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.True(h.Manager.IsUnexplored(centerView));
    }

    [Fact]
    public void IsExploredOutsideGridStaysFalseEvenWhenAllCellsExplored()
    {
        using var scope = new PatchScope();
        Harness h = CreateHarness(minSector: -2, maxSector: 2, sectorSize: 100f);
        FillGrid(h.Manager._exploredSectors, true);
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));

        // Grid world span is [-200, 300) x [-200, 300). Shapes completely outside must still return false!
        var outsideRotRect = new RotRect(new Vector2(2000f, 2000f), new Vector2(100f, 100f), Direction.Zero);
        var outsideCircle = new Circle(new Vector2(-2000f, -2000f), 50f);
        var outsideRect = new Rect(1000f, 1000f, 80f, 80f);
        Assert.False(h.Manager.IsExplored(outsideRotRect));
        Assert.False(h.Manager.IsExplored(outsideCircle));
        Assert.False(h.Manager.IsExplored(outsideRect));

        // Shapes inside the grid still return true, and point overload outside grid stays true (vanilla).
        var insideRotRect = new RotRect(Vector2.Zero, new Vector2(50f, 50f), Direction.Zero);
        var insideCircle = new Circle(Vector2.Zero, 25f);
        Assert.True(h.Manager.IsExplored(insideRotRect));
        Assert.True(h.Manager.IsExplored(insideCircle));
        Assert.True(h.Manager.IsExplored(new Vector2(2000f, 2000f)));
    }

    [Fact]
    public void DisableExplorationDoesNotFakeZeroUnexploredCount()
    {
        using var scope = new PatchScope();
        Harness h = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f, disableExploration: true);
        FillGrid(h.Manager._exploredSectors, true);
        h.Manager._exploredSectors[1, 1] = false;
        h.Manager._exploredSectors[2, 2] = false;

        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int count));
        Assert.Equal(2, count);
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));

        var viewAll = new RotRect(Vector2.Zero, new Vector2(1000f, 1000f), Direction.Zero);
        // While DisableExploration.Confirmed == true, vanilla returns false.
        Assert.False(h.Manager.IsUnexplored(viewAll));

        // Turning DisableExploration back off mid-game must immediately report the 2 unexplored cells.
        h.GameMode.DisableExploration = new MPValue<bool>(false);
        Assert.True(h.Manager.IsUnexplored(viewAll));
    }

    [Fact]
    public void ReadContentFromRecountsDeserializedResetAndInvalidatesOnException()
    {
        using var scope = new PatchScope();
        using var env = new HeadlessRulesAndClockScope(textureSizeFactor: 1);
        Harness h = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f); // 3x3 grid
        FillGrid(h.Manager._exploredSectors, true);
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));

        var deserializable = (IGenericContentDeserializable)h.Manager;
        var viewAll = new RotRect(Vector2.Zero, new Vector2(1000f, 1000f), Direction.Zero);

        // 1. Deserialize partial 3x3 grid (4 false cells).
        var partialGrid = new Fast2DArray<bool>(3, 3);
        FillGrid(partialGrid, true);
        partialGrid[0, 0] = false;
        partialGrid[0, 1] = false;
        partialGrid[2, 1] = false;
        partialGrid[2, 2] = false;
        deserializable.ReadContentFrom(new FakeSerialReader(target => ((ExplorationManager)target)._exploredSectors = partialGrid), null, null);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int afterPartial));
        Assert.Equal(4, afterPartial);
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.True(h.Manager.IsUnexplored(viewAll));

        // 2. Deserialize 100% explored 3x3 grid -> UnexploredCount == 0.
        var fullGrid = new Fast2DArray<bool>(3, 3);
        FillGrid(fullGrid, true);
        deserializable.ReadContentFrom(new FakeSerialReader(target => ((ExplorationManager)target)._exploredSectors = fullGrid), null, null);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int afterFull));
        Assert.Equal(0, afterFull);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.False(h.Manager.IsUnexplored(viewAll));

        // 3. Deserialize mismatched dimensions (2x2 != 3x3) -> vanilla allocates fresh 3x3 all-false grid.
        var wrongSizeGrid = new Fast2DArray<bool>(2, 2);
        FillGrid(wrongSizeGrid, true);
        deserializable.ReadContentFrom(new FakeSerialReader(target => ((ExplorationManager)target)._exploredSectors = wrongSizeGrid), null, null);
        Assert.Equal(3, h.Manager._exploredSectors.Width);
        Assert.Equal(3, h.Manager._exploredSectors.Height);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int afterReset));
        Assert.Equal(9, afterReset);
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.True(h.Manager.IsUnexplored(viewAll));

        // 4. Real ObjectBitsSerializer.ReadContent (vanilla save-load / Bench reveal path) -> UnexploredCount == 0 and alpha == 0.
        var serializer = new ObjectBitsSerializer();
        var revealed = new Fast2DArray<bool>(3, 3);
        Array.Fill(revealed.InternalArray, true);
        var node = new OBNode();
        serializer.Write(node.GetOrMakeChild(nameof(ExplorationManager._exploredSectors)), revealed);
        serializer.ReadContent(node, h.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int afterObjectBits));
        Assert.Equal(0, afterObjectBits);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.False(h.Manager.IsUnexplored(viewAll));
        for (int x = 0; x < 3; x++)
            for (int y = 0; y < 3; y++)
                Assert.Equal(0, h.Texture[x, y].A);

        // 5. Exception during ReadContentFrom invalidates tracked state (fails closed to vanilla).
        Assert.Throws<InvalidOperationException>(() =>
            deserializable.ReadContentFrom(new FakeSerialReader(_ => throw new InvalidOperationException("corrupt save")), null, null));
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
    }

    [Fact]
    public void UpdateExploredSectorsParityOnTransitionsAndPreservesRadarBreadcrumbsAndHashWhenZero()
    {
        using var env = new HeadlessRulesAndClockScope(textureSizeFactor: 1);

        // Vanilla reference run (before installing patches).
        Harness vanilla = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f); // 3x3: [-100..200)
        SeedFiveUnexploredCells(vanilla.Manager._exploredSectors, vanilla.Texture);
        RunRadarSequence(vanilla);
        int vanillaMidHash = ComputeHash(vanilla.Manager);
        vanilla.Mode.CustomRadarCircles = [new Circle(new Vector2(150f, 150f), 140f)]; // explores remaining 2 cells
        vanilla.Ships._radarCircleRefreshBuster++;
        vanilla.Manager.UpdateExploredSectors();
        int vanillaFinalHash = ComputeHash(vanilla.Manager);

        // Patched run with identical inputs.
        using var scope = new PatchScope();
        Harness patched = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f);
        SeedFiveUnexploredCells(patched.Manager._exploredSectors, patched.Texture);
        ExplorationFastPath.Recount(patched.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(patched.Manager, out int startCount));
        Assert.Equal(5, startCount);

        // Tick 1: radar explores 3 of the 5 false cells -> count drops 5 -> 2.
        patched.Mode.CustomRadarCircles = [new Circle(new Vector2(-50f, -50f), 110f)];
        patched.Ships._radarCircleRefreshBuster = 1;
        patched.Manager.UpdateExploredSectors();
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(patched.Manager, out int afterTick1));
        Assert.Equal(2, afterTick1);
        Assert.Equal(CountActualFalse(patched.Manager._exploredSectors), afterTick1);
        Assert.False(ExplorationFastPath.IsAllExplored(patched.Manager));

        // Tick 2: same radar circle (already explored cells) -> zero extra decrements.
        patched.Ships._radarCircleRefreshBuster = 2;
        patched.Manager.UpdateExploredSectors();
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(patched.Manager, out int afterTick2));
        Assert.Equal(2, afterTick2);
        Assert.Equal(vanillaMidHash, ComputeHash(patched.Manager));

        // Tick 3: radar explores remaining 2 false cells -> count drops 2 -> 0, texture alpha cleared to 0.
        patched.Mode.CustomRadarCircles = [new Circle(new Vector2(150f, 150f), 140f)];
        patched.Ships._radarCircleRefreshBuster = 3;
        patched.Manager.UpdateExploredSectors();
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(patched.Manager, out int afterTick3));
        Assert.Equal(0, afterTick3);
        Assert.True(ExplorationFastPath.IsAllExplored(patched.Manager));
        Assert.Equal(vanilla.Manager._exploredSectors.InternalArray, patched.Manager._exploredSectors.InternalArray);
        Assert.Equal(vanillaFinalHash, ComputeHash(patched.Manager));
        for (int x = 0; x < 3; x++)
            for (int y = 0; y < 3; y++)
                Assert.Equal(0, patched.Texture[x, y].A);

        // Tick 4 (UnexploredCount == 0): FixedUpdate skips cell loops while preserving radar refresh, breadcrumbs, and hash.
        patched.Texture.ResetWriteCount();
        patched.Mode.CustomRadarCircles = [new Circle(new Vector2(50f, 50f), 9999f)];
        patched.Ships._radarCircleRefreshBuster = 42;
        int breadcrumbCalls = 0;
        var spy = new Harmony("exploration.fastpath.tests.breadcrumb-spy");
        MethodInfo breadcrumbMethod = AccessTools.Method(typeof(ExplorationManager), "UpdateBreadcrumbTrails", Type.EmptyTypes)!;
        _breadcrumbSpyCallback = () => breadcrumbCalls++;
        spy.Patch(breadcrumbMethod, prefix: new HarmonyMethod(typeof(ExplorationFastPathTests), nameof(BreadcrumbSpyPrefix)));
        try
        {
            InvokeFixedUpdate(patched.Manager);
        }
        finally
        {
            spy.Unpatch(breadcrumbMethod, HarmonyPatchType.All, spy.Id);
            _breadcrumbSpyCallback = null;
        }

        Assert.True(patched.Ships._detRadarCirclesByTeam.TryGetValue(0, out SimShipsManager.TeamSightCircles? team0));
        Assert.Equal(42u, team0.RefreshNum);
        Assert.Single(team0.Circles);
        Assert.Equal(1, breadcrumbCalls);
        Assert.Equal(0, patched.Texture.WriteCount);
        Assert.Equal(vanillaFinalHash, ComputeHash(patched.Manager));
        Assert.True(ExplorationFastPath.TrySkipUpdateExploredSectors(patched.Manager));
    }

    [Fact]
    public void ForeignPatchAndDisableFallBackToVanilla()
    {
        using var scope = new PatchScope();
        Harness h = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f);
        FillGrid(h.Manager._exploredSectors, true);
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));

        ExplorationFastPath.SetForeign("foreign test owner");
        Assert.False(ExplorationFastPath.Active);
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));

        ExplorationFastPath.SetForeign(null);
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));

        ExplorationFastPath.Disable();
        Assert.False(ExplorationFastPath.Ready);
        Assert.False(ExplorationFastPath.Active);
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));
    }

    [Fact]
    public void ForeignRemovalClearsCachedAllExploredState()
    {
        using var scope = new PatchScope();
        Harness h = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f);
        FillGrid(h.Manager._exploredSectors, true);

        ExplorationFastPath.SetForeign("A");
        ExplorationFastPath.Recount(h.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int trackedWhileForeign));
        Assert.Equal(0, trackedWhileForeign);

        // Simulate a foreign patch mutating a cell back to false while foreign mode is active.
        h.Manager._exploredSectors[0, 0] = false;
        ExplorationFastPath.SetForeign("A");
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));

        // Leaving foreign mode must clear cached state so stale UnexploredCount == 0 cannot reactivate.
        ExplorationFastPath.SetForeign(null);
        Assert.True(ExplorationFastPath.Active);
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
        var viewAll = new RotRect(new Vector2(-500f, -500f), new Vector2(1000f, 1000f), Direction.Zero);
        Assert.True(h.Manager.IsUnexplored(viewAll));

        // Repeated SetForeign(null) stays idempotent and keeps valid tracked state intact.
        FillGrid(h.Manager._exploredSectors, true);
        ExplorationFastPath.Recount(h.Manager);
        ExplorationFastPath.SetForeign(null);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int countAfterNoop));
        Assert.Equal(0, countAfterNoop);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));
        Assert.False(h.Manager.IsUnexplored(viewAll));
    }

    [Fact]
    public void CtorPostfixNullGridAndUnexpectedDecrementFailClosed()
    {
        using var scope = new PatchScope();
        Harness h = CreateHarness(minSector: -1, maxSector: 1, sectorSize: 100f);
        FillGrid(h.Manager._exploredSectors, true);
        h.Manager._exploredSectors[0, 0] = false;

        ExplorationFastPath.CtorHook.Postfix(h.Manager);
        Assert.True(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out int initial));
        Assert.Equal(1, initial);

        // Transitioning 1 -> 0 works; an extra decrement when already at 0 invalidates tracking (fail-closed).
        ExplorationFastPath.OnCellExplored(h.Manager);
        Assert.True(ExplorationFastPath.IsAllExplored(h.Manager));
        ExplorationFastPath.OnCellExplored(h.Manager);
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));

        // Null grid in CtorHook.Postfix/Recount removes tracking cleanly without throwing.
        h.Manager._exploredSectors = null!;
        ExplorationFastPath.CtorHook.Postfix(h.Manager);
        Assert.False(ExplorationFastPath.TryGetTrackedUnexploredCount(h.Manager, out _));
        Assert.False(ExplorationFastPath.IsAllExplored(h.Manager));
    }

    private static void SeedFiveUnexploredCells(Fast2DArray<bool> grid, FakeTexture tex)
    {
        FillGrid(grid, true);
        (int X, int Y)[] unexplored = [(0, 0), (1, 0), (0, 1), (2, 1), (2, 2)];
        foreach ((int x, int y) in unexplored)
        {
            grid[x, y] = false;
            tex[x, y] = new IntColor(255, 255, 255);
        }
    }

    private static void RunRadarSequence(Harness h)
    {
        h.Mode.CustomRadarCircles = [new Circle(new Vector2(-50f, -50f), 110f)];
        h.Ships._radarCircleRefreshBuster = 1;
        h.Manager.UpdateExploredSectors();
        h.Ships._radarCircleRefreshBuster = 2;
        h.Manager.UpdateExploredSectors();
    }

    private static int CountActualFalse(Fast2DArray<bool> grid) =>
        grid.InternalArray.Count(static b => !b);

    private static Action? _breadcrumbSpyCallback;
    private static void BreadcrumbSpyPrefix() => _breadcrumbSpyCallback?.Invoke();

    private static int ComputeHash(ExplorationManager manager)
    {
        IntegrityHash hash = IntegrityHash.Alloc();
        try
        {
            manager.GetIntegrityHash(hash);
            return hash.Hash;
        }
        finally
        {
            hash.Release();
        }
    }

    private static void InvokeFixedUpdate(ExplorationManager manager) =>
        AccessTools.Method(typeof(ExplorationManager), "FixedUpdate", [typeof(FixedUpdater), typeof(SceneRoot)])!
            .Invoke(manager, [null, null]);

    private static void FillGrid(Fast2DArray<bool> grid, bool value) => Array.Fill(grid.InternalArray, value);

    private static ExplorationManager CreateDetachedManager(int minSector, int maxSector, float sectorSize, bool allExplored)
    {
        int size = maxSector - minSector + 1;
        var manager = (ExplorationManager)RuntimeHelpers.GetUninitializedObject(typeof(ExplorationManager));
        AccessTools.Field(typeof(ExplorationManager), "_minSector")!.SetValue(manager, minSector);
        AccessTools.Field(typeof(ExplorationManager), "_maxSector")!.SetValue(manager, maxSector);
        AccessTools.Field(typeof(ExplorationManager), "_sectorSize")!.SetValue(manager, sectorSize);
        manager._exploredSectors = new Fast2DArray<bool>(size, size);
        if (allExplored) FillGrid(manager._exploredSectors, true);
        return manager;
    }

    private static Harness CreateHarness(int minSector, int maxSector, float sectorSize, bool disableExploration = false)
    {
        int size = maxSector - minSector + 1;
        var gameMode = (CareerGameModeManager)RuntimeHelpers.GetUninitializedObject(typeof(CareerGameModeManager));
        gameMode.DisableExploration = new MPValue<bool>(disableExploration);

        var game = (GameRoot)RuntimeHelpers.GetUninitializedObject(typeof(GameRoot));
        AccessTools.Field(typeof(GameRoot), "<Mode>k__BackingField")!.SetValue(game, gameMode);
        AccessTools.Field(typeof(GameRoot), "<LocalPlayerIndex>k__BackingField")?.SetValue(game, -4);

        var mode = (FakeSimModeManager)RuntimeHelpers.GetUninitializedObject(typeof(FakeSimModeManager));
        mode.CustomRadarCircles = [];

        var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
        AccessTools.Field(typeof(SimRoot), "<Game>k__BackingField")!.SetValue(sim, game);
        AccessTools.Field(typeof(SimRoot), "<Mode>k__BackingField")!.SetValue(sim, mode);

        var ships = (SimShipsManager)RuntimeHelpers.GetUninitializedObject(typeof(SimShipsManager));
        AccessTools.Field(typeof(SimComponent), "<Sim>k__BackingField")!.SetValue(ships, sim);
        AccessTools.Field(typeof(SimShipsManager), "_ships")!.SetValue(ships, new List<Ship>());
        AccessTools.Field(typeof(SimShipsManager), "_detRadarCirclesByTeam")!.SetValue(ships, new ConcurrentDictionary<int, SimShipsManager.TeamSightCircles>());
        AccessTools.Field(typeof(SimShipsManager), "_visualRadarCirclesByTeam")!.SetValue(ships, new ConcurrentDictionary<int, SimShipsManager.TeamSightCircles>());
        AccessTools.Field(typeof(SimRoot), "<Ships>k__BackingField")!.SetValue(sim, ships);

        var texture = new FakeTexture(size, size);
        var manager = (ExplorationManager)RuntimeHelpers.GetUninitializedObject(typeof(ExplorationManager));
        AccessTools.Field(typeof(SimComponent), "<Sim>k__BackingField")!.SetValue(manager, sim);
        AccessTools.Field(typeof(ExplorationManager), "_minSector")!.SetValue(manager, minSector);
        AccessTools.Field(typeof(ExplorationManager), "_maxSector")!.SetValue(manager, maxSector);
        AccessTools.Field(typeof(ExplorationManager), "_sectorSize")!.SetValue(manager, sectorSize);
        manager._exploredSectors = new Fast2DArray<bool>(size, size);
        AccessTools.Field(typeof(ExplorationManager), "_unexploredTex")!.SetValue(manager, texture);
        AccessTools.Field(typeof(ExplorationManager), "_breadcrumbTrails")!.SetValue(manager, new Dictionary<ObjectID, ExplorationManager.BreadcrumbTrail>());

        return new Harness(manager, ships, mode, gameMode, texture);
    }

    private sealed record Harness(
        ExplorationManager Manager,
        SimShipsManager Ships,
        FakeSimModeManager Mode,
        CareerGameModeManager GameMode,
        FakeTexture Texture);

    private sealed class PatchScope : IDisposable
    {
        private readonly Harmony _harmony = new(Patcher.HarmonyId);

        internal PatchScope()
        {
            foreach ((MethodBase target, Type patch) in ExplorationFastPath.Targets)
            {
                _harmony.Patch(
                    target,
                    prefix: Hook(patch, "Prefix"),
                    postfix: Hook(patch, "Postfix"),
                    transpiler: Hook(patch, "Transpiler"),
                    finalizer: Hook(patch, "Finalizer"));
            }
            Assert.True(ExplorationFastPath.InitializeInstalled());
        }

        private static HarmonyMethod? Hook(Type patch, string name) =>
            patch.GetMethod(name, BindingFlags.Public | BindingFlags.Static) is { } m ? new HarmonyMethod(m) : null;

        public void Dispose()
        {
            ExplorationFastPath.Disable();
            ExplorationFastPath.SetForeign(null);
            foreach ((MethodBase target, _) in ExplorationFastPath.Targets)
                _harmony.Unpatch(target, HarmonyPatchType.All, Patcher.HarmonyId);
        }
    }

    private sealed class HeadlessRulesAndClockScope : IDisposable
    {
        private readonly Assets? _prevAssets;
        private readonly RealTimeClock? _prevClock;

        internal HeadlessRulesAndClockScope(int textureSizeFactor)
        {
            FieldInfo assetsField = AccessTools.Field(typeof(GameApp), "s_assets")
                ?? throw new MissingFieldException(nameof(GameApp), "s_assets");
            _prevAssets = (Assets?)assetsField.GetValue(null);
            _prevClock = App.Clock;

            var explorationRules = (ExplorationRules)RuntimeHelpers.GetUninitializedObject(typeof(ExplorationRules));
            explorationRules.UnexploredTextureSizeFactor = textureSizeFactor;
            explorationRules.BreadcrumbPoints = 8;
            explorationRules.BreadcrumbPointDistance = 10f;

            var careerRules = (CareerModeRules)RuntimeHelpers.GetUninitializedObject(typeof(CareerModeRules));
            careerRules.Exploration = explorationRules;

            var rules = (Rules)RuntimeHelpers.GetUninitializedObject(typeof(Rules));
            rules.CareerMode = careerRules;

            var assets = (Assets)RuntimeHelpers.GetUninitializedObject(typeof(Assets));
            AccessTools.Field(typeof(Assets), "<Rules>k__BackingField")!.SetValue(assets, rules);
            assetsField.SetValue(null, assets);

            var clock = (RealTimeClock)RuntimeHelpers.GetUninitializedObject(typeof(RealTimeClock));
            AccessTools.Field(typeof(Clock), "<Time>k__BackingField")!.SetValue(clock, Time.PositiveInfinity);
            App.Setters.Clock = clock;
        }

        public void Dispose()
        {
            AccessTools.Field(typeof(GameApp), "s_assets")!.SetValue(null, _prevAssets);
            App.Setters.Clock = _prevClock!;
        }
    }

    private sealed class FakeSimModeManager : SimModeManager
    {
        internal Circle[] CustomRadarCircles = [];

        private FakeSimModeManager() : base(null!) { }

        public override bool TeamHasUnlimitedSightRange(int team) => false;
        public override bool TeamHasUnlimitedRadar(int team) => false;

        public override void GetCustomRadarCircles(int team, ICollection<(Circle Circle, object Source)> radarCircles)
        {
            for (int i = 0; i < CustomRadarCircles.Length; i++)
                radarCircles.Add((CustomRadarCircles[i], this));
        }
    }

    private sealed class FakeTexture : Texture
    {
        private readonly IntColor[,]? _pixels;

        internal int WriteCount { get; private set; }

        internal FakeTexture(int width, int height)
            : base(new CreationParameters(null, IntColor.Zero, false, false, CompressionFormat.None), PerformanceMode.Dynamic, new IntVector2(width, height)) =>
            _pixels = new IntColor[width, height];

        internal void ResetWriteCount() => WriteCount = 0;

        public override IntColor this[int x, int y, int mipLevel = 0]
        {
            get => _pixels![x, y];
            set
            {
                _pixels![x, y] = value;
                WriteCount++;
            }
        }

        public override IntVector2 ActualSize => _pixels == null ? default : new(_pixels.GetLength(0), _pixels.GetLength(1));
        public override int MipLevels => 1;
        public override TextureSampleMode SampleMode { get; set; }
        public override TextureUVMode UMode { get; set; }
        public override TextureUVMode VMode { get; set; }
        public override string? DebugName { get; set; }
        public override Texture Clone(PerformanceMode perfMode) => throw new NotSupportedException();
        public override void Resize(IntVector2? newSize, int? newMipLevels, bool keepData) => throw new NotSupportedException();
        public override void Reload(TextureData data) => throw new NotSupportedException();
        public override nint GetUnsafeTempPointer(int mipLevel, out int strideBytes, bool readOnly) => throw new NotSupportedException();
        public override IntVector2 GetMipLevelSize(int mipLevel) => ActualSize;
        public override GraphicsManager GetGraphicsManager() => throw new NotSupportedException();
    }

    private sealed class FakeSerialReader(Action<object> onReflectiveRead) : GenericSerialReader
    {
        public override object SourceKey => this;
        public override bool HasPath(string path) => false;
        public override object Read(Type type, ReadFlags flags = ReadFlags.None, ProgressTracker? progressTracker = null, MemberInfo? member = null) => throw new NotSupportedException();
        public override object ReadFromPath(string path, Type type, ReadFlags flags = ReadFlags.None, ProgressTracker? progressTracker = null, MemberInfo? member = null) => throw new NotSupportedException();
        public override bool TryReadFromPath(string path, Type type, out object? value, ReadFlags flags = ReadFlags.None, ProgressTracker? progressTracker = null, MemberInfo? member = null) { value = null; return false; }
        public override void ReadContent(object target, Type type, ReadFlags flags = ReadFlags.None, ProgressTracker? progressTracker = null, MemberInfo? member = null) => throw new NotSupportedException();
        public override void ReadContentFromPath(string path, object target, Type type, ReadFlags flags = ReadFlags.None, ProgressTracker? progressTracker = null, MemberInfo? member = null) => throw new NotSupportedException();
        public override bool TryReadContentFromPath(string path, object target, Type type, ReadFlags flags = ReadFlags.None, ProgressTracker? progressTracker = null, MemberInfo? member = null) => false;
        public override void ReflectiveRead(object target, Type type, bool forceNoOption = false, ProgressTracker? progressTracker = null, MemberInfo? member = null) => onReflectiveRead(target);
        public override void ReflectiveReadFromPath(string path, object target, Type type, bool forceNoOption = false, ProgressTracker? progressTracker = null, MemberInfo? member = null) => throw new NotSupportedException();
        public override bool TryReflectiveReadFromPath(string path, object target, Type type, bool forceNoOption = false, ProgressTracker? progressTracker = null, MemberInfo? member = null) => false;
        public override GenericSerialReader GetReaderForPath(string relativePath) => throw new NotSupportedException();
        public override bool TryGetReaderForPath(string relativePath, out GenericSerialReader reader) { reader = null!; return false; }
        public override GenericSerialReader GetReaderWithCustomDeserializers(params IGenericDeserializer[] customDeserializers) => throw new NotSupportedException();
        public override GenericSerialReader GetReaderWithCustomContentDeserializers(params IGenericContentDeserializer[] customContentDeserializers) => throw new NotSupportedException();
        public override ITrackingContext? CreateTrackingContext() => null;
    }
}
