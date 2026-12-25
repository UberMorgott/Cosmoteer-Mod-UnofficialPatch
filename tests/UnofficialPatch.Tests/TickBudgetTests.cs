using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Simulation;
using Halfling.Application;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

public sealed class TickBudgetTests
{
    private const double I = 1.0 / 30;            // tick interval
    private const double B = TickBudget.Share / 60; // budget at 60 fps target

    [Fact]
    public void OnUnlessKilled()
    {
        Assert.True(TickBudget.IsRequested(null));
        Assert.True(TickBudget.IsRequested("1"));
        Assert.False(TickBudget.IsRequested("0"));
    }

    [Fact]
    public void X1SlowMotionPauseAndUnknownCostAreUntouched()
    {
        foreach (double scale in new[] { 1.0, 0.5, 0.0, double.NaN })
            Assert.Equal(0.0167, TickBudget.Cap(0.0167, scale, 0.035, B, I));
        Assert.Equal(0.0167, TickBudget.Cap(0.0167, 8, 0, B, I));
    }

    [Fact]
    public void CheapTicksAtX8AreUntouched()
    {
        // 1 ms ticks: budget fits ~10.8 ticks, x8 at 60 fps wants ~4.
        Assert.Equal(1.0 / 60, TickBudget.Cap(1.0 / 60, 8, 0.001, B, I), 12);
    }

    [Fact]
    public void ExpensiveTicksAtX8GetNoMoreGameTimeThanX1()
    {
        double vanilla = 1.0 / 60, real = TickBudget.Cap(vanilla, 8, 0.035, B, I);
        Assert.Equal(vanilla, real * 8, 12); // x1's game time: same ticks per frame as x1
    }

    [Fact]
    public void MediumTicksFillTheBudget()
    {
        double cost = 0.005, real = TickBudget.Cap(1.0 / 60, 8, cost, B, I);
        Assert.Equal(B, real * 8 / I * cost, 12); // ticks this frame x cost = budget
    }

    [Fact]
    public void X8ThatFitsTheFrameIsUntouched()
    {
        // Codex counterexample: 60 fps, 3 ms ticks, 2 ms other work: 4 ticks (12 ms) fit 16.7 ms.
        double frame = 1.0 / 60, budget = TickBudget.Budget(frame, 0.002);
        Assert.Equal(frame, TickBudget.Cap(frame, 8, 0.003, budget, I), 12);
    }

    [Fact]
    public void BudgetIsTheFrameRestButAtLeastTheShare()
    {
        Assert.Equal(1.0 / 60 - 0.002, TickBudget.Budget(1.0 / 60, 0.002), 12);
        Assert.Equal(TickBudget.Share / 60, TickBudget.Budget(1.0 / 60, 0.015), 12);
        Assert.Equal(1.0 / 60, TickBudget.Budget(1.0 / 60, 0), 12);
    }

    [Fact]
    public void AverageStartsAtFirstSampleThenSmooths()
    {
        Assert.Equal(0.02, TickBudget.Average(0, 0.02));
        Assert.Equal(0.02 + TickBudget.Alpha * 0.01, TickBudget.Average(0.02, 0.03), 12);
    }

    [Fact]
    public void TranspilerReplacesOnlyTheDeltaTimeCall()
    {
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(TickBudget.Pacing.Update);
        List<CodeInstruction> code = TickBudget.Pacing.Transpiler(PatchProcessor.GetOriginalInstructions(TickBudget.Pacing.Update)).ToList();
        Assert.Equal(original.Count, code.Count);
        Assert.Equal(1, original.Count(ci => ci.Calls(TickBudget.Pacing.Vanilla)));
        Assert.DoesNotContain(code, ci => ci.Calls(TickBudget.Pacing.Vanilla));
        int i = original.FindIndex(ci => ci.Calls(TickBudget.Pacing.Vanilla));
        Assert.True(code[i].Calls(AccessTools.Method(typeof(TickBudget.Pacing), nameof(TickBudget.Pacing.DeltaTime))));
        Assert.Equal(OpCodes.Call, code[i].opcode);
        for (int k = 0; k < code.Count; k++)
            if (k != i) Assert.Equal(original[k].ToString(), code[k].ToString());
    }

    [Fact]
    public void TranspilerRejectsChangedIl()
    {
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(TickBudget.Pacing.Update);
        original.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => TickBudget.Pacing.Transpiler(original).ToList());
    }

    [Fact]
    public void PatchesOnlySinglePlayerManager()
    {
        Assert.Equal(typeof(SPManager), TickBudget.Pacing.Update.DeclaringType);
        Assert.True(typeof(SPManager).IsSealed);
        Assert.False(typeof(RecordableSPManager).IsSubclassOf(typeof(SPManager)));
    }

    [Fact]
    public void DisableUnsubscribesDirectorAndResetsState()
    {
        static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)!;
        var director = (Director)RuntimeHelpers.GetUninitializedObject(typeof(Director));
        var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
        FieldInfo startEvent = Field(typeof(Director), "FrameStarting");
        FieldInfo endEvent = Field(typeof(Director), "FrameEnded");
        TickBudget.Disable();
        try
        {
            TickBudget.Subscribe(director);
            Assert.NotNull(startEvent.GetValue(director));
            Assert.NotNull(endEvent.GetValue(director));
            TickBudget.Prefix(out long start);
            TickBudget.Postfix(sim, start - 10_000);
            ((EventHandler<EventArgs>)startEvent.GetValue(director)!).Invoke(director, EventArgs.Empty);
            ((EventHandler<EventArgs>)endEvent.GetValue(director)!).Invoke(director, EventArgs.Empty);
            Assert.True((double)Field(typeof(TickBudget), "_tickCost").GetValue(null)! > 0);
            Assert.NotEqual(0L, (long)Field(typeof(TickBudget), "_frameStart").GetValue(null)!);

            TickBudget.Disable();
            Assert.Null(startEvent.GetValue(director));
            Assert.Null(endEvent.GetValue(director));
            Assert.Null(Field(typeof(TickBudget), "_director").GetValue(null));
            Assert.Equal(0.0, (double)Field(typeof(TickBudget), "_tickCost").GetValue(null)!);
            Assert.Equal(0.0, (double)Field(typeof(TickBudget), "_otherCost").GetValue(null)!);
            Assert.Equal(0.0, (double)Field(typeof(TickBudget), "_ticksInFrame").GetValue(null)!);
            Assert.Equal(0L, (long)Field(typeof(TickBudget), "_frameStart").GetValue(null)!);
            Assert.False(((WeakReference<SimRoot?>)Field(typeof(TickBudget), "_sim").GetValue(null)!).TryGetTarget(out _));
            TickBudget.Disable(); // idempotent
        }
        finally
        {
            TickBudget.Disable();
        }
    }
}