using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Data;
using Cosmoteer.Resources;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Networks;
using Cosmoteer.Ships.Networks.Queries;
using Cosmoteer.Ships.Parts;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection(nameof(SubnetworkQueryIterTests))]
public sealed class SubnetworkQueryIterTests
{
    private const string TestId = "morgott.unofficialpatch.tests.subnetworkqueryiter";

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(SubnetworkQueryIter.IsRequested("0"));
        Assert.True(SubnetworkQueryIter.IsRequested(null));
        Assert.True(SubnetworkQueryIter.IsRequested("1"));
        Assert.Equal(7, SubnetworkQueryIter.Targets.Length);
        Assert.Equal(7, SubnetworkQueryIter.Patches.Length);
        Assert.All(SubnetworkQueryIter.Targets, t =>
        {
            Assert.True(SharedGenericRetarget.IsShared(t.Target));
            Assert.Empty(Patcher.FindR2RInliners(t.Target));
        });
    }

    [Fact]
    public void TranspilerMatchesRealGameIl()
    {
        foreach (SubnetworkQueryIter.Spec spec in SubnetworkQueryIter.Targets)
        {
            List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(spec.Target);
            List<CodeInstruction> code = SubnetworkQueryIter.Transpiler(original, spec.Target).ToList();
            Assert.Equal(spec.ArgCount + 3, code.Count);
            Assert.Equal(OpCodes.Ldarg_0, code[0].opcode);
            Assert.Equal(OpCodes.Call, code[^2].opcode);
            var helper = Assert.IsAssignableFrom<MethodInfo>(code[^2].operand);
            Assert.Equal(typeof(SubnetworkQueryIter), helper.DeclaringType);
            Assert.Equal(spec.HelperName, helper.Name);
            Assert.Equal([typeof(Part), typeof(PartComponent)], helper.GetGenericArguments());
            Assert.Equal(OpCodes.Ret, code[^1].opcode);
        }
    }

    [Fact]
    public void TranspilerRejectsChangedIl()
    {
        foreach (SubnetworkQueryIter.Spec spec in SubnetworkQueryIter.Targets)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(spec.Target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            Assert.Throws<InvalidOperationException>(() => SubnetworkQueryIter.Transpiler(code, spec.Target).ToList());
        }
    }

    /// <summary>
    /// Patching only <c>SubnetworkQueryCache&lt;Part, PartComponent&gt;</c> intercepts both live part and blueprint caches
    /// through shared canonical code, preserves exact 5-dict order and lazy field-read timing, invokes mod-hookable
    /// <c>OnCacheResourceOperationStarted</c>/<c>Ended</c>, and allocates 0 bytes on warm calls.
    /// </summary>
    [Fact]
    public void PreservesOrderTimingCallbacksAndZeroAllocForPartAndBlueprint()
    {
        var patch = new Harmony(TestId);
        var stubs = new Harmony(TestId + ".stubs");
        try
        {
            foreach (SubnetworkQueryIter.Spec spec in SubnetworkQueryIter.Targets)
                patch.Patch(spec.Target, transpiler: new HarmonyMethod(typeof(SubnetworkQueryIter), nameof(SubnetworkQueryIter.Transpiler)));

            VerifyCache<Part, PartComponent>(stubs);
            VerifyCache<BlueprintPart, BlueprintPartComponent>(stubs);
        }
        finally
        {
            patch.UnpatchAll(TestId);
            foreach (SubnetworkQueryIter.Spec spec in SubnetworkQueryIter.Targets)
                _ = SharedGenericRetarget.RestoreIfUnpatched(spec.Target);
            stubs.UnpatchAll(TestId + ".stubs");
        }

        // Post-unpatch true vanilla OnSubnetworkRebuild must run cleanly for both Part and BlueprintPart.
        RunRealRebuild<Part, PartComponent>();
        RunRealRebuild<BlueprintPart, BlueprintPartComponent>();
    }

    private static void RunRealRebuild<TPart, TComponent>()
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        var subnet = new PartSubnetwork<TPart, TComponent>(null!);
        _ = subnet.Queries.QueryResourceSources(MakeResourceQuery("rebuild"));
        subnet._queryCache.OnSubnetworkRebuild();
    }

    [Fact]
    public void UpdateAndRemovalHelpersRespectPreferRebuild()
    {
        var stubs = new Harmony(TestId + ".rebuildstubs");
        try
        {
            VerifyPreferRebuild<Part, PartComponent>(stubs);
            VerifyPreferRebuild<BlueprintPart, BlueprintPartComponent>(stubs);
        }
        finally
        {
            stubs.UnpatchAll(TestId + ".rebuildstubs");
        }
    }

    [ThreadStatic] private static List<string>? _events;
    [ThreadStatic] private static Action? _onFirstStart;

    private static void VerifyCache<TPart, TComponent>(Harmony stubs)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        var cache = new SubnetworkQueryCache<TPart, TComponent>((PartSubnetwork<TPart, TComponent>)RuntimeHelpers.GetUninitializedObject(typeof(PartSubnetwork<TPart, TComponent>)));
        var source = new SubnetworkResourceSourceQueryResult<TPart, TComponent>(cache, MakeResourceQuery("a"));
        var sink = new SubnetworkResourceSinkQueryResult<TPart, TComponent>(cache, MakeResourceQuery("b"));
        var value = new SubnetworkValueQueryResult<TPart, TComponent>(cache, MakeValueQuery());
        var toggle = new SubnetworkToggleQueryResult<TPart, TComponent>(cache, MakeToggleQuery());
        var trigger = new SubnetworkTriggerQueryResult<TPart, TComponent>(MakeTriggerQuery());

        cache._resourceSourceQueries = new() { [source.Query] = source };
        cache._resourceSinkQueries = new() { [sink.Query] = sink };
        cache._valueQueries = new() { [value.Query] = value };
        cache._toggleQueries = new() { [toggle.Query] = toggle };
        // Leave _triggerQueries null initially to prove exact vanilla collection-read timing:
        // creating _triggerQueries during the _resourceSourceQueries callback must still visit it in the same pass.
        cache._triggerQueries = null;

        // Patch virtual start/end on each concrete BaseSubnetworkQueryResult instantiation (distinct TData struct).
        Type[] baseTypes = [source.GetType().BaseType!, sink.GetType().BaseType!, value.GetType().BaseType!, toggle.GetType().BaseType!, trigger.GetType().BaseType!];
        var startPrefix = new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordStart));
        var endPrefix = new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordEnd));
        foreach (Type bt in baseTypes)
        {
            stubs.Patch(AccessTools.Method(bt, "OnCacheResourceOperationStarted"), prefix: startPrefix);
        }
        foreach (Type ct in new[] { source.GetType(), sink.GetType(), value.GetType(), toggle.GetType(), trigger.GetType().BaseType! })
        {
            stubs.Patch(AccessTools.Method(ct, "OnCacheResourceOperationEnded"), prefix: endPrefix);
        }

        _events = [];
        _onFirstStart = () =>
        {
            _onFirstStart = null;
            cache._triggerQueries = new() { [trigger.Query] = trigger };
        };
        try
        {
            cache.OnResourceOperationStart();
            Assert.True(cache.ResourceOperationOngoing);
            Assert.Equal(
                [
                    "start:SubnetworkResourceSourceQueryResult`2:True",
                    "start:SubnetworkResourceSinkQueryResult`2:True",
                    "start:SubnetworkValueQueryResult`2:True",
                    "start:SubnetworkToggleQueryResult`2:True",
                    "start:SubnetworkTriggerQueryResult`2:True",
                ],
                _events);

            _events.Clear();
            cache.OnResourceOperationEnd();
            Assert.False(cache.ResourceOperationOngoing);
            Assert.Equal(
                [
                    "end:SubnetworkResourceSourceQueryResult`2:False",
                    "end:SubnetworkResourceSinkQueryResult`2:False",
                    "end:SubnetworkValueQueryResult`2:False",
                    "end:SubnetworkToggleQueryResult`2:False",
                    "end:SubnetworkTriggerQueryResult`2:False",
                ],
                _events);
        }
        finally
        {
            _events = null;
            _onFirstStart = null;
            stubs.UnpatchAll(TestId + ".stubs");
        }

        // Warm zero-allocation check (with no test recording callbacks).
        cache.OnResourceOperationStart();
        cache.OnResourceOperationEnd();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            cache.OnResourceOperationStart();
            cache.OnResourceOperationEnd();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    private static void VerifyPreferRebuild<TPart, TComponent>(Harmony stubs)
        where TPart : CommonBasePart
        where TComponent : class, IPartComponent<TPart>
    {
        var subnet = (PartSubnetwork<TPart, TComponent>)RuntimeHelpers.GetUninitializedObject(typeof(PartSubnetwork<TPart, TComponent>));
        var cache = new SubnetworkQueryCache<TPart, TComponent>(subnet);
        var emptySource = new SubnetworkResourceSourceQueryResult<TPart, TComponent>(cache, MakeResourceQuery("empty"));
        var populatedSource = new SubnetworkResourceSourceQueryResult<TPart, TComponent>(cache, MakeResourceQuery("full"));
        populatedSource._data.Add(default); // DataCount == 1 -> PreferRebuild == false
        cache._resourceSourceQueries = new()
        {
            [emptySource.Query] = emptySource,
            [populatedSource.Query] = populatedSource,
        };

        Type baseType = emptySource.GetType().BaseType!;
        stubs.Patch(AccessTools.Method(baseType, "Rebuild"), prefix: new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordRebuild)));
        stubs.Patch(AccessTools.Method(baseType, "Update"), prefix: new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordUpdate)));
        stubs.Patch(AccessTools.Method(baseType, "OnNodeRemoved"), prefix: new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordNodeRemoved)));
        stubs.Patch(AccessTools.Method(baseType, "OnSubnetAdded"), prefix: new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordSubnetAdded)));
        stubs.Patch(AccessTools.Method(baseType, "OnSubnetRemoved"), prefix: new HarmonyMethod(typeof(SubnetworkQueryIterTests), nameof(RecordSubnetRemoved)));

        _events = [];
        try
        {
            SubnetworkQueryIter.RunOnSubnetworkRebuild(cache);
            Assert.Equal(["rebuild:0", "rebuild:1"], _events);

            _events.Clear();
            SubnetworkQueryIter.RunOnSubnetworkUpdated(cache, null, null, new Dictionary<PartSubnetwork<TPart, TComponent>, bool>());
            Assert.Equal(["rebuild:0", "update:1"], _events);

            _events.Clear();
            SubnetworkQueryIter.RunOnSubnetworkNodeRemoved(cache, null!);
            Assert.Equal(["rebuild:0", "nodeRemoved:1"], _events);

            _events.Clear();
            SubnetworkQueryIter.RunOnAccessibleSubnetworkAdded(cache, subnet);
            Assert.Equal(["rebuild:0", "subnetAdded:1"], _events);

            _events.Clear();
            SubnetworkQueryIter.RunOnAccessibleSubnetworkRemoved(cache, subnet);
            Assert.Equal(["rebuild:0", "subnetRemoved:1"], _events);
        }
        finally
        {
            _events = null;
            stubs.UnpatchAll(TestId + ".rebuildstubs");
        }
    }

    private static PartNetworkResourceQuery MakeResourceQuery(string id) =>
        new(new ID<ResourceRules>(id), default!);

    private static PartNetworkValueQuery MakeValueQuery() => default;

    private static PartNetworkToggleQuery MakeToggleQuery() => default;

    private static PartNetworkTriggerQuery MakeTriggerQuery() => default;

    public static bool RecordStart(object __instance, object[] __args)
    {
        bool ongoing = (bool)__args[0].GetType().GetProperty("ResourceOperationOngoing")!.GetValue(__args[0])!;
        _events?.Add($"start:{__instance.GetType().Name}:{ongoing}");
        _onFirstStart?.Invoke();
        return false;
    }

    public static bool RecordEnd(object __instance, object[] __args)
    {
        bool ongoing = (bool)__args[0].GetType().GetProperty("ResourceOperationOngoing")!.GetValue(__args[0])!;
        _events?.Add($"end:{__instance.GetType().Name}:{ongoing}");
        return false;
    }

    public static bool RecordRebuild(object __instance)
    {
        int count = (int)__instance.GetType().GetProperty("DataCount")!.GetValue(__instance)!;
        _events?.Add("rebuild:" + count);
        return false;
    }

    public static bool RecordUpdate(object __instance)
    {
        int count = (int)__instance.GetType().GetProperty("DataCount")!.GetValue(__instance)!;
        _events?.Add("update:" + count);
        return false;
    }

    public static bool RecordNodeRemoved(object __instance)
    {
        int count = (int)__instance.GetType().GetProperty("DataCount")!.GetValue(__instance)!;
        _events?.Add("nodeRemoved:" + count);
        return false;
    }

    public static bool RecordSubnetAdded(object __instance)
    {
        int count = (int)__instance.GetType().GetProperty("DataCount")!.GetValue(__instance)!;
        _events?.Add("subnetAdded:" + count);
        return false;
    }

    public static bool RecordSubnetRemoved(object __instance)
    {
        int count = (int)__instance.GetType().GetProperty("DataCount")!.GetValue(__instance)!;
        _events?.Add("subnetRemoved:" + count);
        return false;
    }
}
