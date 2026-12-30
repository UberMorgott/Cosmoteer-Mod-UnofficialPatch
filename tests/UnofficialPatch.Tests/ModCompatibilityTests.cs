using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class ModCompatibilityTests : IDisposable
{
    private const string ForeignOwnerId = "com.test.foreign.mod";
    private readonly Harmony _foreign = new(ForeignOwnerId);
    private readonly Harmony _ours = new(Patcher.HarmonyId);
    private readonly List<string> _logs = [];

    public ModCompatibilityTests()
    {
        object logGate = AccessTools.Field(typeof(Log), "Gate").GetValue(null)!;
        var lastByKey = (Dictionary<string, long>)AccessTools.Field(typeof(Log), "LastByKey").GetValue(null)!;
        lock (logGate)
        {
            lastByKey.Clear();
        }

        Log.TestSink = line =>
        {
            lock (_logs)
            {
                _logs.Add(line);
            }
        };
    }

    public void Dispose()
    {
        Log.TestSink = null;
        try
        {
            if (Harmony.HasAnyPatches(Patcher.HarmonyId))
            {
                Patcher.RollBack(() => _ours.UnpatchAll(Patcher.HarmonyId));
            }
            else
            {
                Patcher.RollBack(static () => { });
            }
        }
        finally
        {
            _foreign.UnpatchAll(ForeignOwnerId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForeignPatchOnPlayerMoneyBeforeApplySkipsOnlyPlayerMoneyGroup(bool useTranspiler)
    {
        if (useTranspiler)
        {
            _foreign.Patch(PlayerMoney.Target, transpiler: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpTranspiler)));
        }
        else
        {
            _foreign.Patch(PlayerMoney.Target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));
        }

        Assert.True(Patcher.Apply());

        Assert.False(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.False(HasOwner(PlayerMoneyFlush.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PlayerMoney.Target, ForeignOwnerId));

        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(WorldExitLeakFixes.GameGuiDisposeTarget, Patcher.HarmonyId));
        Assert.True(HasOwner(WorldExitLeakFixes.SimRootDisposeTarget, Patcher.HarmonyId));
        Assert.True(HasOwner(BlueprintQueryIndex.CanApplyBlueprintsTarget, Patcher.HarmonyId));
        Assert.True(HasOwner(RoofSetupSkip.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(ShaderConstantBoxing.Targets[0], Patcher.HarmonyId));
        Assert.True(WorldExitLeakFixes.Active);
        Assert.True(BlueprintQueryIndex.Active);
        Assert.True(RoofSetupSkip.Active);
        Assert.True(D3D11StateCache.Active);

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("PlayerMoney", StringComparison.Ordinal)
            && l.Contains("AddMoney", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchOnPlayerMoneyFlushBeforeApplySkipsEntirePlayerMoneyGroup()
    {
        _foreign.Patch(PlayerMoneyFlush.Target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.False(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.False(HasOwner(PlayerMoneyFlush.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));
        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("PlayerMoney", StringComparison.Ordinal)
            && l.Contains("ExecuteQueued", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchOnShaderConstantBoxingBeforeApplySkipsBoxingAndD3D11StateCache()
    {
        MethodInfo boxingTarget = ShaderConstantBoxing.Targets[0];
        _foreign.Patch(boxingTarget, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.All(ShaderConstantBoxing.Targets, t => Assert.False(HasOwner(t, Patcher.HarmonyId)));
        Assert.All(D3D11StateCache.AllPatches, p => Assert.False(HasOwner(p.Target, Patcher.HarmonyId)));
        Assert.False(D3D11StateCache.Ready);
        Assert.False(D3D11StateCache.Active);

        Assert.True(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PlayerMoneyFlush.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RoofSetupSkip.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));
        Assert.True(RoofSetupSkip.Active);
        Assert.True(WorldExitLeakFixes.Active);
        Assert.True(BlueprintQueryIndex.Active);

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("ShaderConstantBoxing", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("D3D11StateCache", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchOnNonBoxingD3D11StateCacheBeforeApplySkipsOnlyD3D11StateCache()
    {
        MethodBase bindToContext = D3D11StateCache.AllPatches[0].Target;
        _foreign.Patch(bindToContext, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.All(D3D11StateCache.AllPatches, p => Assert.False(HasOwner(p.Target, Patcher.HarmonyId)));
        Assert.False(D3D11StateCache.Ready);
        Assert.All(ShaderConstantBoxing.Targets, t => Assert.True(HasOwner(t, Patcher.HarmonyId)));
        Assert.True(RoofSetupSkip.Active);

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("D3D11StateCache", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
        Assert.DoesNotContain(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("ShaderConstantBoxing", StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchOnRoofSetupSkipBeforeApplySkipsOnlyRoofSetupSkip()
    {
        _foreign.Patch(RoofSetupSkip.Target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.False(HasOwner(RoofSetupSkip.Target, Patcher.HarmonyId));
        Assert.False(RoofSetupSkip.Ready);
        Assert.False(RoofSetupSkip.Active);

        Assert.True(D3D11StateCache.Active);
        Assert.True(WorldExitLeakFixes.Active);
        Assert.True(BlueprintQueryIndex.Active);
        Assert.True(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("RoofSetupSkip", StringComparison.Ordinal)
            && l.Contains("DrawStage", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchLoadedAfterApplyBacksOffCleanlyAtRuntime()
    {
        Assert.True(Patcher.Apply());
        BlueprintToggleEvaluation.BeginValidatedUpdate();
        Assert.True(D3D11StateCache.Active);
        Assert.True(RoofSetupSkip.Active);
        BlueprintToggleEvaluation.EndValidatedUpdate();

        // Foreign patch loads AFTER Patcher.Apply() on D3D11BufferConstant.Update -> D3D11StateCache pauses cleanly.
        _foreign.Patch(ShaderConstantBoxing.Targets[0], prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));
        BlueprintToggleEvaluation.BeginValidatedUpdate();
        Assert.False(D3D11StateCache.Active);
        Assert.True(RoofSetupSkip.Active);
        BlueprintToggleEvaluation.EndValidatedUpdate();

        // Foreign patch loads AFTER Patcher.Apply() on ShipRenderer.DrawStage -> RoofSetupSkip pauses cleanly.
        _foreign.Patch(RoofSetupSkip.Target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));
        BlueprintToggleEvaluation.BeginValidatedUpdate();
        Assert.False(D3D11StateCache.Active);
        Assert.False(RoofSetupSkip.Active);
        BlueprintToggleEvaluation.EndValidatedUpdate();

        // Removing the late foreign patches restores both on the next validated update.
        _foreign.UnpatchAll(ForeignOwnerId);
        BlueprintToggleEvaluation.BeginValidatedUpdate();
        Assert.True(D3D11StateCache.Active);
        Assert.True(RoofSetupSkip.Active);
        BlueprintToggleEvaluation.EndValidatedUpdate();
    }

    [Fact]
    public void ForeignPatchOnDirectorDoUpdateBeforeApplySkipsEvaluationScopeAllConsumersAndSharedRetarget()
    {
        _foreign.Patch(BlueprintEvaluationScope.Target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.False(HasOwner(BlueprintEvaluationScope.Target, Patcher.HarmonyId));
        Assert.False(BlueprintToggleEvaluation.IsValidatedUpdate);
        Assert.False(SharedGenericRetarget.IsEnabled);

        Assert.False(BlueprintToggleUpdates.Ready);
        Assert.False(SmoothedActiveSet.Ready);
        Assert.False(ColorUpdateStayRegistered.Ready);
        Assert.False(ThermalValueCoalesce.Ready);
        Assert.False(AtlasRangeUpload.Ready);
        Assert.False(D3D11StateCache.Ready);
        Assert.False(D3D11StateCache.Active);
        Assert.False(CrewQuadRangeUpload.Ready);
        Assert.False(ManagedQuadColorFastPath.Ready);
        Assert.False(RoofSetupSkip.Ready);
        Assert.False(RoofSetupSkip.Active);
        Assert.False(ExplorationFastPath.Ready);
        Assert.False(ExplorationFastPath.Active);

        Assert.All(BlueprintToggleUpdates.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(SmoothedActiveSet.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(ColorUpdateStayRegistered.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(ThermalValueCoalesce.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(AtlasRangeUpload.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(D3D11StateCache.AllPatches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(CrewQuadRangeUpload.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(ManagedQuadColorFastPath.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(RoofSetupSkip.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));
        Assert.All(ExplorationFastPath.Patches, p => Assert.False(HasPatch(p.Target, Patcher.HarmonyId, p.Patch)));

        // Shared generic targets stay unpatched without ApplyRetargetFallback host.
        Assert.All(
            Patcher.Patches.Where(static p => SharedGenericRetarget.IsShared(p.Target)),
            p => Assert.False(HasOwner(p.Target, Patcher.HarmonyId)));

        // Independent non-shared groups stay active.
        Assert.True(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(WorldExitLeakFixes.GameGuiDisposeTarget, Patcher.HarmonyId));
        Assert.True(HasOwner(BlueprintQueryIndex.CanApplyBlueprintsTarget, Patcher.HarmonyId));
        Assert.True(WorldExitLeakFixes.Active);
        Assert.True(BlueprintQueryIndex.Active);

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("BlueprintEvaluationScope", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("D3D11StateCache", StringComparison.Ordinal)
            && l.Contains("BlueprintEvaluationScope", StringComparison.Ordinal));
        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("ExplorationFastPath", StringComparison.Ordinal)
            && l.Contains("BlueprintEvaluationScope", StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchOnPathingBfsMoveNextBeforeApplySkipsPathingBfsPool()
    {
        _foreign.Patch(PathingBfsPool.BfsMoveNextMethod, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.False(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.BfsMoveNextMethod, ForeignOwnerId));
        Assert.True(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(D3D11StateCache.Active);
        Assert.True(ExplorationFastPath.Active);

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("PathingBfsPool", StringComparison.Ordinal)
            && l.Contains("MoveNext", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
    }

    [Fact]
    public void ForeignPatchOnIsDataDirtyIntBeforeApplySkipsShaderConstantBoxingAndD3D11StateCache()
    {
        MethodInfo isDataDirtyInt = ShaderConstantBoxing.IsDataDirtyDefinition.MakeGenericMethod(typeof(int));
        _foreign.Patch(isDataDirtyInt, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));

        Assert.True(Patcher.Apply());

        Assert.All(ShaderConstantBoxing.Targets, t => Assert.False(HasOwner(t, Patcher.HarmonyId)));
        Assert.All(D3D11StateCache.AllPatches, p => Assert.False(HasOwner(p.Target, Patcher.HarmonyId)));
        Assert.False(D3D11StateCache.Ready);
        Assert.False(D3D11StateCache.Active);
        Assert.True(HasOwner(isDataDirtyInt, ForeignOwnerId));

        Assert.True(HasOwner(PlayerMoney.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(RepairOverclockFix.Target, Patcher.HarmonyId));
        Assert.True(HasOwner(PathingBfsPool.Target, Patcher.HarmonyId));
        Assert.True(RoofSetupSkip.Active);

        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("ShaderConstantBoxing", StringComparison.Ordinal)
            && l.Contains("IsDataDirty", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
        Assert.Contains(_logs, l => l.Contains(" WRN ", StringComparison.Ordinal)
            && l.Contains("D3D11StateCache", StringComparison.Ordinal)
            && l.Contains("IsDataDirty", StringComparison.Ordinal)
            && l.Contains(ForeignOwnerId, StringComparison.Ordinal));
    }

    [Fact]
    public void ApplyHandlesGroupResolutionFailureAndRollsBackWithoutReResolvingGroups()
    {
        Assert.False(Patcher.Apply(() => throw new MissingMethodException("MissingGameType", "MissingMethod")));
        Assert.False(Harmony.HasAnyPatches(Patcher.HarmonyId));
        Assert.Contains(_logs, l => l.Contains("MissingGameType", StringComparison.Ordinal));
        Assert.Contains(_logs, l => l.Contains("Unofficial Patch DISABLED", StringComparison.Ordinal));
    }

    [Fact]
    public void DriftedVanillaIlOnForeignOwnedGroupStillRollsBackEverything()
    {
        _foreign.Patch(PlayerMoney.Target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));
        Patcher.PatchGroup[] groups =
        [
            new("RepairOverclockFix", RepairOverclockFix.Patches),
            new("DriftedPlayerMoney", [(PlayerMoney.Target, typeof(DriftedIlPatch))]),
        ];

        Assert.False(Patcher.Apply(groups));
        Assert.False(Harmony.HasAnyPatches(Patcher.HarmonyId));
    }

    [Theory]
    [InlineData("prefix")]
    [InlineData("postfix")]
    [InlineData("transpiler")]
    [InlineData("finalizer")]
    public void FindForeignOwnerDetectsAllHookKinds(string kind)
    {
        MethodInfo target = typeof(ModCompatibilityTests).GetMethod(nameof(SyntheticTarget), BindingFlags.Static | BindingFlags.NonPublic)!;
        switch (kind)
        {
            case "prefix":
                _foreign.Patch(target, prefix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPrefix)));
                break;
            case "postfix":
                _foreign.Patch(target, postfix: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpPostfix)));
                break;
            case "transpiler":
                _foreign.Patch(target, transpiler: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpTranspiler)));
                break;
            case "finalizer":
                _foreign.Patch(target, finalizer: new HarmonyMethod(typeof(ModCompatibilityTests), nameof(NoOpFinalizer)));
                break;
        }

        Assert.Equal(ForeignOwnerId, Patcher.FindForeignOwner(target));
    }

    private static bool HasOwner(MethodBase target, string owner) =>
        Harmony.GetPatchInfo(target)?.Owners.Contains(owner) == true;

    private static bool HasPatch(MethodBase target, string owner, Type patchType)
    {
        Patches? info = Harmony.GetPatchInfo(target);
        if (info == null) return false;
        return info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)
            .Any(p => p.owner == owner && p.PatchMethod.DeclaringType == patchType);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SyntheticTarget() { }

    private static void NoOpPrefix() { }
    private static void NoOpPostfix() { }
    private static Exception? NoOpFinalizer(Exception? __exception) => __exception;
    private static IEnumerable<CodeInstruction> NoOpTranspiler(IEnumerable<CodeInstruction> instructions) => instructions;

    private static class DriftedIlPatch
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, "0000000000000000000000000000000000000000000000000000000000000000", "PlayerState.AddMoney");
    }
}
