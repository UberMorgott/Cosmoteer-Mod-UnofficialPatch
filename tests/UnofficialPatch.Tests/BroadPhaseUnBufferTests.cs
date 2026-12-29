using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using Halfling.Physics2D.Collision;
using Halfling.Physics2D.Dynamics;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class BroadPhaseUnBufferTests
{
    private const string TestId = "morgott.unofficialpatch.tests.broadphaseunbuffer";

    private static Harmony PatchAll(string suffix)
    {
        var harmony = new Harmony(TestId + "." + suffix);
        var transpiler = new HarmonyMethod(typeof(BroadPhaseUnBuffer), nameof(BroadPhaseUnBuffer.Transpiler));
        foreach (MethodInfo target in BroadPhaseUnBuffer.Targets)
        {
            harmony.Patch(target, transpiler: transpiler);
        }
        return harmony;
    }

    private static AABB Box(float x, float y, float half = 1f) =>
        new(new Vector2(x - half, y - half), new Vector2(x + half, y + half));

    private static int AddTagged(DynamicTreeBroadPhase<BodyFixtureProxy> bp, AABB aabb, int tag, Category cat = Category.Cat1, Category mask = Category.All)
    {
        int id = bp.AddProxy(ref aabb, cat, mask);
        var proxy = new BodyFixtureProxy { AABB = aabb, ChildIndex = tag, ProxyId = id };
        bp.SetProxy(id, ref proxy);
        return id;
    }

    private static List<(int IdA, int TagA, int IdB, int TagB)> CollectPairs(DynamicTreeBroadPhase<BodyFixtureProxy> bp)
    {
        var pairs = new List<(int, int, int, int)>();
        bp.UpdatePairs((ref BodyFixtureProxy a, ref BodyFixtureProxy b) =>
            pairs.Add((a.ProxyId, a.ChildIndex, b.ProxyId, b.ChildIndex)));
        return pairs;
    }

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(BroadPhaseUnBuffer.IsRequested("0"));
        Assert.True(BroadPhaseUnBuffer.IsRequested(null));
        Assert.True(BroadPhaseUnBuffer.IsRequested("1"));
    }

    [Fact]
    public void TargetsAreSpecializedAndHaveNoR2RInliners()
    {
        Assert.Equal(5, BroadPhaseUnBuffer.Targets.Length);
        Assert.Equal(5, BroadPhaseUnBuffer.Patches.Length);
        foreach (MethodInfo target in BroadPhaseUnBuffer.Targets)
        {
            Assert.False(SharedGenericRetarget.IsShared(target));
            Assert.Empty(Patcher.FindR2RInliners(target));
        }
    }

    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        BroadPhaseUnBuffer.ValidateNative();
        foreach (MethodInfo target in BroadPhaseUnBuffer.Targets)
        {
            List<CodeInstruction> code = BroadPhaseUnBuffer.Transpiler(PatchProcessor.GetOriginalInstructions(target), target).ToList();
            string expected = target.Name switch
            {
                nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.RemoveProxy) => nameof(BroadPhaseUnBuffer.UnBufferMove),
                nameof(DynamicTreeBroadPhase<BodyFixtureProxy>.UpdatePairs) => nameof(BroadPhaseUnBuffer.ClearMoveBuffer),
                _ => nameof(BroadPhaseUnBuffer.BufferMove),
            };
            Assert.Contains(code, ci => ci.operand is MethodInfo m && m.DeclaringType == typeof(BroadPhaseUnBuffer) && m.Name == expected);
        }
    }

    [Fact]
    public void TranspilersRejectChangedIl()
    {
        foreach (MethodInfo target in BroadPhaseUnBuffer.Targets)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            Assert.Throws<InvalidOperationException>(() => BroadPhaseUnBuffer.Transpiler(code, target).ToList());
        }
    }

    [Fact]
    public void DuplicateBufferMoveAndUnBufferMoveRemovesAllEntries()
    {
        Harmony harmony = PatchAll("duplicates");
        try
        {
            var bp = new DynamicTreeBroadPhase<BodyFixtureProxy>();
            int a = AddTagged(bp, Box(0f, 0f, 2f), 10);
            int b = AddTagged(bp, Box(0.5f, 0f, 2f), 20);
            int c = AddTagged(bp, Box(1f, 0f, 2f), 30);

            for (int i = 0; i < 6; i++)
            {
                AABB moved = Box(i * 0.1f, 0f, 2f);
                bp.MoveProxy(a, ref moved, new Vector2(0.1f, 0f));
                bp.TouchProxy(a);
            }
            Assert.Equal(3, bp._moveCount);

            bp.RemoveProxy(a);
            Assert.Equal(2, bp._moveCount);
            for (int i = 0; i < bp._moveCount; i++)
            {
                Assert.NotEqual(a, bp._moveBuffer[i]);
            }

            (int IdA, int TagA, int IdB, int TagB) pair = Assert.Single(CollectPairs(bp));
            Assert.Equal((Math.Min(b, c), b < c ? 20 : 30, Math.Max(b, c), b < c ? 30 : 20), pair);
            Assert.Equal(0, bp._moveCount);

            // Removing an unbuffered proxy after UpdatePairs is a clean O(1) no-op.
            bp.TouchProxy(c);
            bp.RemoveProxy(b);
            Assert.Equal(1, bp._moveCount);
            Assert.Equal(c, bp._moveBuffer[0]);
            Assert.Empty(CollectPairs(bp));
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".duplicates");
        }
    }

    [Fact]
    public void ProxyIdReuseWithinSameStep()
    {
        Harmony harmony = PatchAll("reuse");
        try
        {
            var bp = new DynamicTreeBroadPhase<BodyFixtureProxy>();
            int p0 = AddTagged(bp, Box(0f, 0f, 2f), 100);
            int p1 = AddTagged(bp, Box(0.5f, 0f, 2f), 200);
            for (int i = 0; i < 4; i++)
            {
                AABB moved = Box(0.05f * i, 0f, 2f);
                bp.MoveProxy(p0, ref moved, Vector2.Zero);
            }

            bp.RemoveProxy(p0);
            int reused = AddTagged(bp, Box(0.2f, 0f, 2f), 300);
            Assert.Equal(p0, reused);

            (int IdA, int TagA, int IdB, int TagB) pair = Assert.Single(CollectPairs(bp));
            Assert.Equal((Math.Min(reused, p1), reused < p1 ? 300 : 200, Math.Max(reused, p1), reused < p1 ? 200 : 300), pair);

            // Reuse and remove again before the next UpdatePairs: must report nothing.
            bp.RemoveProxy(reused);
            int reused2 = AddTagged(bp, Box(0.2f, 0f, 2f), 400);
            Assert.Equal(p0, reused2);
            bp.TouchProxy(reused2);
            bp.TouchProxy(reused2);
            bp.RemoveProxy(reused2);
            Assert.Empty(CollectPairs(bp));
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".reuse");
        }
    }

    [Fact]
    public void CallbackMutationsDuringUpdatePairsMatchVanilla()
    {
        static (List<(int, int, int, int)> First, List<(int, int, int, int)> Second) RunScenario()
        {
            var bp = new DynamicTreeBroadPhase<BodyFixtureProxy>();
            int a = AddTagged(bp, Box(0f, 0f, 2f), 1);
            _ = AddTagged(bp, Box(0.5f, 0f, 2f), 2);
            int c = AddTagged(bp, Box(50f, 0f, 2f), 3);
            bool mutated = false;
            var first = new List<(int, int, int, int)>();
            bp.UpdatePairs((ref BodyFixtureProxy pa, ref BodyFixtureProxy pb) =>
            {
                first.Add((pa.ProxyId, pa.ChildIndex, pb.ProxyId, pb.ChildIndex));
                if (mutated) return;
                mutated = true;
                bp.RemoveProxy(a);
                AABB cMoved = Box(50.5f, 0f, 2f);
                bp.MoveProxy(c, ref cMoved, new Vector2(0.5f, 0f));
                _ = AddTagged(bp, Box(51f, 0f, 2f), 4);
            });
            List<(int, int, int, int)> second = CollectPairs(bp);
            return (first, second);
        }

        var vanilla = RunScenario();
        Harmony harmony = PatchAll("callback");
        try
        {
            var patched = RunScenario();
            Assert.Equal(vanilla.First, patched.First);
            Assert.Equal(vanilla.Second, patched.Second);
            Assert.Single(patched.Second);
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".callback");
        }
    }

    [Fact]
    public void PrePatchBufferedMovesAreCompactedAndUnbuffered()
    {
        var bp = new DynamicTreeBroadPhase<BodyFixtureProxy>();
        int a = AddTagged(bp, Box(0f, 0f, 2f), 1);
        int b = AddTagged(bp, Box(0.5f, 0f, 2f), 2);
        for (int i = 0; i < 4; i++) bp.TouchProxy(a);
        Assert.Equal(6, bp._moveCount); // vanilla appended duplicates

        Harmony harmony = PatchAll("prepatch");
        try
        {
            bp.RemoveProxy(a);
            Assert.Equal(1, bp._moveCount);
            Assert.Equal(b, bp._moveBuffer[0]);
            Assert.Empty(CollectPairs(bp));
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".prepatch");
        }
    }

    [Fact]
    public void MultipleInstancesAreIsolated()
    {
        Harmony harmony = PatchAll("isolated");
        try
        {
            var bp1 = new DynamicTreeBroadPhase<BodyFixtureProxy>();
            var bp2 = new DynamicTreeBroadPhase<BodyFixtureProxy>();

            int a1 = AddTagged(bp1, Box(0f, 0f, 2f), 1);
            int b1 = AddTagged(bp1, Box(0.5f, 0f, 2f), 2);
            int a2 = AddTagged(bp2, Box(0f, 0f, 2f), 11);
            int b2 = AddTagged(bp2, Box(0.5f, 0f, 2f), 12);
            Assert.Equal(a1, a2);
            Assert.Equal(b1, b2);

            bp1.RemoveProxy(a1);
            Assert.Empty(CollectPairs(bp1));
            Assert.Single(CollectPairs(bp2));
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".isolated");
        }
    }

    [Fact]
    public void RollBackClearsIndicesSoReapplyTracksVanillaClearedProxies()
    {
        var bp = new DynamicTreeBroadPhase<BodyFixtureProxy>();
        Harmony? harmony = PatchAll("rollback.1");
        try
        {
            int a = AddTagged(bp, Box(0f, 0f, 2f), 1);
            int b = AddTagged(bp, Box(0.5f, 0f, 2f), 2);
            Assert.Equal(2, bp._moveCount);

            BroadPhaseUnBuffer.Disable();
            harmony.UnpatchAll(TestId + ".rollback.1");
            harmony = null;

            (int IdA, int TagA, int IdB, int TagB) vanillaPair = Assert.Single(CollectPairs(bp));
            Assert.Equal((Math.Min(a, b), a < b ? 1 : 2, Math.Max(a, b), a < b ? 2 : 1), vanillaPair);
            Assert.Equal(0, bp._moveCount);

            harmony = PatchAll("rollback.2");
            bp.TouchProxy(a);
            Assert.Equal(1, bp._moveCount);

            (int IdA, int TagA, int IdB, int TagB) reappliedPair = Assert.Single(CollectPairs(bp));
            Assert.Equal(vanillaPair, reappliedPair);
        }
        finally
        {
            if (harmony != null)
            {
                harmony.UnpatchAll(harmony.Id);
            }
            BroadPhaseUnBuffer.Disable();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void FuzzWorkloadMatchesVanillaBitForBit(int seed)
    {
        (List<PairEvent> vanillaLog, FuzzStats vanillaStats) = RunFuzz(seed);
        Harmony harmony = PatchAll($"fuzz.{seed}");
        try
        {
            (List<PairEvent> patchedLog, FuzzStats patchedStats) = RunFuzz(seed);
            Assert.Equal(vanillaLog, patchedLog);
            Assert.Equal(vanillaStats, patchedStats);
            Assert.True(patchedStats.Pairs > 500, $"only {patchedStats.Pairs} pairs");
            Assert.True(patchedStats.ReusedIds > 20, $"only {patchedStats.ReusedIds} reused IDs");
            Assert.True(patchedStats.DuplicateMoves > 50, $"only {patchedStats.DuplicateMoves} duplicate moves");
        }
        finally
        {
            harmony.UnpatchAll(TestId + $".fuzz.{seed}");
        }
    }

    private readonly record struct PairEvent(int Op, int IdA, int TagA, int IdB, int TagB);
    private readonly record struct FuzzStats(int Pairs, int ReusedIds, int DuplicateMoves);

    private static (List<PairEvent> Log, FuzzStats Stats) RunFuzz(int seed)
    {
        var rng = new Random(seed);
        var bp = new DynamicTreeBroadPhase<BodyFixtureProxy>();
        var active = new List<(int Id, float X, float Y)>();
        var removedThisStep = new HashSet<int>();
        var movedThisStep = new HashSet<int>();
        var log = new List<PairEvent>();
        Category[] cats = [Category.Cat1, Category.Cat2, Category.Cat1 | Category.Cat2];
        int nextTag = 1, reusedIds = 0, duplicateMoves = 0;

        for (int op = 0; op < 1200; op++)
        {
            int action = active.Count < 8 ? 0 : rng.Next(100);
            if (action < 25)
            {
                float x = (float)(rng.NextDouble() * 20.0 - 10.0);
                float y = (float)(rng.NextDouble() * 20.0 - 10.0);
                Category c = cats[rng.Next(cats.Length)];
                Category m = cats[rng.Next(cats.Length)];
                int id = AddTagged(bp, Box(x, y, 1.5f), nextTag++, c, m);
                if (removedThisStep.Remove(id)) reusedIds++;
                movedThisStep.Add(id);
                active.Add((id, x, y));
            }
            else if (action < 58)
            {
                int idx = rng.Next(active.Count);
                (int id, float x, float y) = active[idx];
                // Mix small moves (stay inside fat AABB) and large moves (reinsert in tree).
                float scale = rng.Next(2) == 0 ? 0.05f : 3.0f;
                float dx = (float)((rng.NextDouble() * 2.0 - 1.0) * scale);
                float dy = (float)((rng.NextDouble() * 2.0 - 1.0) * scale);
                x = Math.Clamp(x + dx, -12f, 12f);
                y = Math.Clamp(y + dy, -12f, 12f);
                AABB moved = Box(x, y, 1.5f);
                bp.MoveProxy(id, ref moved, new Vector2(dx, dy));
                if (!movedThisStep.Add(id)) duplicateMoves++;
                active[idx] = (id, x, y);
            }
            else if (action < 72)
            {
                int id = active[rng.Next(active.Count)].Id;
                bp.TouchProxy(id);
                if (!movedThisStep.Add(id)) duplicateMoves++;
            }
            else if (action < 90)
            {
                int idx = rng.Next(active.Count);
                int id = active[idx].Id;
                bp.RemoveProxy(id);
                active.RemoveAt(idx);
                movedThisStep.Remove(id);
                removedThisStep.Add(id);
            }
            else
            {
                int currentOp = op;
                bp.UpdatePairs((ref BodyFixtureProxy a, ref BodyFixtureProxy b) =>
                    log.Add(new PairEvent(currentOp, a.ProxyId, a.ChildIndex, b.ProxyId, b.ChildIndex)));
                removedThisStep.Clear();
                movedThisStep.Clear();
            }
        }

        // Flush any remaining buffered moves at the end of the workload.
        bp.UpdatePairs((ref BodyFixtureProxy a, ref BodyFixtureProxy b) =>
            log.Add(new PairEvent(1200, a.ProxyId, a.ChildIndex, b.ProxyId, b.ChildIndex)));

        return (log, new FuzzStats(log.Count, reusedIds, duplicateMoves));
    }
}
