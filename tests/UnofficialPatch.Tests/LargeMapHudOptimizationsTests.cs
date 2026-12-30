using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.GalaxyMap;
using Cosmoteer.Game;
using Cosmoteer.Game.Gui;
using Cosmoteer.Localization;
using Cosmoteer.Modes.Career.Missions;
using Cosmoteer.Ships;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.Doodads;
using Halfling;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Gui;
using Halfling.Gui.Components;
using Halfling.Gui.Components.Children;
using Halfling.Gui.Components.Graphics;
using Halfling.Gui.Components.Rects;
using Halfling.Gui.Components.Toggles;
using Halfling.Pooling;
using Halfling.Timing;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class LargeMapHudOptimizationsTests
{
    private const string TestId = "morgott.unofficialpatch.tests.largemaphud";

    [Fact]
    public void KillSwitchAndTargetsAreValid()
    {
        Assert.False(LargeMapHudOptimizations.IsRequested("0"));
        Assert.True(LargeMapHudOptimizations.IsRequested(null));
        Assert.True(LargeMapHudOptimizations.IsRequested("1"));
        Assert.Equal(8, LargeMapHudOptimizations.Targets.Length);
        Assert.Equal(8, LargeMapHudOptimizations.Patches.Length);
        Assert.All(LargeMapHudOptimizations.Targets, t =>
        {
            Assert.False(SharedGenericRetarget.IsShared(t.Target));
            Assert.Empty(Patcher.FindR2RInliners(t.Target));
        });
    }

    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        // 1. Minimap.OnUpdateMinimap: replaces TempList<ObjectIndicatorSource> with pooled TempHashSet populated via AllocKeySet.
        List<CodeInstruction> minimapCode = LargeMapHudOptimizations.Transpiler(
            PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.MinimapOnUpdateMinimap),
            LargeMapHudOptimizations.MinimapOnUpdateMinimap,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Contains(minimapCode, ci => ci.opcode == OpCodes.Call
            && ci.operand is MethodInfo { Name: nameof(LargeMapHudOptimizations.AllocKeySet) } m
            && m.DeclaringType == typeof(LargeMapHudOptimizations));
        Assert.Contains(minimapCode, ci => ci.opcode == OpCodes.Callvirt
            && ci.operand is MethodInfo { Name: nameof(HashSet<ObjectIndicatorSource>.Remove) } m
            && m.DeclaringType == typeof(HashSet<ObjectIndicatorSource>));
        Assert.Contains(minimapCode, ci => ci.opcode == OpCodes.Callvirt
            && ci.operand is MethodInfo { Name: nameof(IDisposable.Dispose) } m
            && m.DeclaringType == typeof(TempHashSet<ObjectIndicatorSource>));
        Assert.DoesNotContain(minimapCode, ci => ci.opcode == OpCodes.Call
            && ci.operand is MethodInfo { Name: nameof(TempList<ObjectIndicatorSource>.Alloc) } m
            && m.DeclaringType == typeof(TempList<ObjectIndicatorSource>)
            && m.GetParameters().Length == 1);

        // 2. GameGui.UpdateIndicators: guards RemoveAll with _alreadySeenIndicators.Count > 0.
        List<CodeInstruction> guiOrig = PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.GameGuiUpdateIndicators);
        List<CodeInstruction> guiCode = LargeMapHudOptimizations.Transpiler(
            PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.GameGuiUpdateIndicators),
            LargeMapHudOptimizations.GameGuiUpdateIndicators,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(guiOrig.Count + 4, guiCode.Count);
        Assert.Contains(guiCode, ci => ci.opcode == OpCodes.Callvirt
            && ci.operand is MethodInfo { Name: "get_Count" } m
            && m.DeclaringType == typeof(Dictionary<ObjectIndicatorSource, Time>));

        // 3. ObjectIndicator.Update: replaces Strings.FormatText with FormatIndicatorDistance (no object[] or float box).
        List<CodeInstruction> indOrig = PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.ObjectIndicatorUpdate);
        List<CodeInstruction> indCode = LargeMapHudOptimizations.Transpiler(
            PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.ObjectIndicatorUpdate),
            LargeMapHudOptimizations.ObjectIndicatorUpdate,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(indOrig.Count - 5, indCode.Count);
        Assert.Contains(indCode, ci => ci.Calls(AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.FormatIndicatorDistance))));
        Assert.DoesNotContain(indCode, ci => ci.operand is MethodInfo { Name: nameof(Strings.FormatText) });

        // 4. MissionManager.ExpireMissionAssociationCaches: routes to ExpireMissionAssociationCachesImpl.
        List<CodeInstruction> expireCode = LargeMapHudOptimizations.Transpiler(
            PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.MissionExpireCaches),
            LargeMapHudOptimizations.MissionExpireCaches,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Equal(3, expireCode.Count);
        Assert.True(expireCode[1].Calls(AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.ExpireMissionAssociationCachesImpl))));

        // 5. MissionManager.ClearAssociateCaches + GetMissionAssociation overloads: notify expiry tracker.
        List<CodeInstruction> clearCode = LargeMapHudOptimizations.Transpiler(
            PatchProcessor.GetOriginalInstructions(LargeMapHudOptimizations.MissionClearCaches),
            LargeMapHudOptimizations.MissionClearCaches,
            new DynamicMethod("x", null, null).GetILGenerator()).ToList();
        Assert.Contains(clearCode, ci => ci.Calls(AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.OnAssociationCachesCleared))));

        foreach (MethodInfo getter in new[]
        {
            LargeMapHudOptimizations.MissionGetShipAssociation,
            LargeMapHudOptimizations.MissionGetPoiAssociation,
            LargeMapHudOptimizations.MissionGetNodeAssociation,
        })
        {
            List<CodeInstruction> getCode = LargeMapHudOptimizations.Transpiler(
                PatchProcessor.GetOriginalInstructions(getter),
                getter,
                new DynamicMethod("x", null, null).GetILGenerator()).ToList();
            Assert.Equal(2, getCode.Count(ci => ci.Calls(AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.OnAssociationCacheWrite)))));
        }
    }

    [Fact]
    public void TranspilersRejectChangedIl()
    {
        foreach ((MethodInfo target, _) in LargeMapHudOptimizations.Targets)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            Assert.Throws<InvalidOperationException>(() =>
                LargeMapHudOptimizations.Transpiler(code, target, new DynamicMethod("x", null, null).GetILGenerator()).ToList());
        }
    }

    [Fact]
    public void MinimapUpdatePreservesOrderRemovalAndDisposesTempHashSet()
    {
        var patch = new Harmony(TestId + ".minimap");
        var spy = new Harmony(TestId + ".minimap.spy");
        using IDisposable setSpy = CountRecycles<TempHashSet<ObjectIndicatorSource>>(static () => TempHashSet<ObjectIndicatorSource>.Alloc().Dispose());
        try
        {
            Type widgetType = typeof(Minimap).GetNestedType("MinimapWidget", BindingFlags.NonPublic)!;
            MethodInfo getObjects = AccessTools.Method(typeof(Minimap), "GetMinimapObjects");
            MethodInfo getWorldRect = AccessTools.Method(typeof(Minimap), "GetMinimapWorldRect");
            MethodInfo widgetUpdate = AccessTools.Method(widgetType, "Update", [typeof(RotRect)]);
            MethodInfo getRotate = AccessTools.PropertyGetter(typeof(Settings), nameof(Settings.RotateMinimap));
            MethodInfo setSelfActive = AccessTools.PropertySetter(typeof(Widget), nameof(Widget.SelfActive));
            MethodInfo childrenRemove = AccessTools.Method(typeof(WidgetChildren<Widget>), nameof(WidgetChildren<Widget>.Remove), [typeof(Widget)]);
            foreach (MethodInfo stub in new[] { getObjects, getWorldRect, widgetUpdate, getRotate, setSelfActive, childrenRemove })
            {
                Assert.True(Patcher.TryDisableInlining(stub, out string? err), err);
            }

            spy.Patch(getObjects, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(GetMinimapObjectsStub)));
            spy.Patch(getWorldRect, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(GetMinimapWorldRectStub)));
            spy.Patch(widgetUpdate, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(MinimapWidgetUpdateStub)));
            spy.Patch(getRotate, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(FalseBoolStub)));
            spy.Patch(setSelfActive, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(childrenRemove, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(RecordChildRemoveStub)));

            patch.Patch(LargeMapHudOptimizations.MinimapOnUpdateMinimap,
                transpiler: new HarmonyMethod(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.Transpiler)));

            var minimap = (Minimap)RuntimeHelpers.GetUninitializedObject(typeof(Minimap));
            object realDict = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(ObjectIndicatorSource), widgetType))!;
            MethodInfo dictAdd = realDict.GetType().GetMethod("Add")!;
            MethodInfo dictContainsKey = realDict.GetType().GetMethod("ContainsKey")!;
            PropertyInfo dictCount = realDict.GetType().GetProperty("Count")!;

            var s1 = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
            var s2 = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
            var s3 = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
            object w1 = RuntimeHelpers.GetUninitializedObject(widgetType);
            object w2 = RuntimeHelpers.GetUninitializedObject(widgetType);
            object w3 = RuntimeHelpers.GetUninitializedObject(widgetType);
            dictAdd.Invoke(realDict, [s1, w1]);
            dictAdd.Invoke(realDict, [s2, w2]);
            dictAdd.Invoke(realDict, [s3, w3]);

            AccessTools.Field(typeof(Minimap), "_widgets").SetValue(minimap, realDict);
            AccessTools.Field(typeof(Minimap), "_northArrowButton").SetValue(minimap, RuntimeHelpers.GetUninitializedObject(typeof(ImageButton)));
            AccessTools.Field(typeof(SimpleBox<Widget>), "<Children>k__BackingField")
                .SetValue(minimap, RuntimeHelpers.GetUninitializedObject(typeof(WidgetChildren<Widget>)));

            var invoke = (Action<object?, EventArgs>)Delegate.CreateDelegate(
                typeof(Action<object?, EventArgs>), minimap, LargeMapHudOptimizations.MinimapOnUpdateMinimap);

            // 1. Keep s3 and s1 in reversed order; s2 is stale and must be removed.
            _disposes = 0;
            _minimapObjects = [s3, s1];
            _minimapUpdated = [];
            _removedChildren = [];
            _minimapThrowOnWidget = null;
            invoke(null, EventArgs.Empty);

            Assert.Equal(new[] { w3, w1 }, _minimapUpdated);
            Assert.Equal(new[] { w2 }, _removedChildren);
            Assert.Equal(2, (int)dictCount.GetValue(realDict)!);
            Assert.True((bool)dictContainsKey.Invoke(realDict, [s1])!);
            Assert.False((bool)dictContainsKey.Invoke(realDict, [s2])!);
            Assert.True((bool)dictContainsKey.Invoke(realDict, [s3])!);
            Assert.Equal(1, _disposes);

            // 2. Exception during widget.Update: TempHashSet must still be recycled via finally.
            _minimapObjects = [s1, s3];
            _minimapThrowOnWidget = w1;
            Assert.Throws<InvalidOperationException>(() => invoke(null, EventArgs.Empty));
            Assert.Equal(2, _disposes);

            // 3. Large map parity (400 widgets, 50 removed): O(M) hashset removes exactly the 50 stale entries and recycles.
            _minimapThrowOnWidget = null;
            dictCount.DeclaringType!.GetMethod("Clear")!.Invoke(realDict, null);
            var allSources = new ShipIndicatorSource[400];
            var allWidgets = new object[400];
            for (int i = 0; i < 400; i++)
            {
                allSources[i] = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
                allWidgets[i] = RuntimeHelpers.GetUninitializedObject(widgetType);
                dictAdd.Invoke(realDict, [allSources[i], allWidgets[i]]);
            }
            _minimapObjects = allSources.Skip(50).ToArray<ObjectIndicatorSource>();
            _minimapUpdated = [];
            _removedChildren = [];
            invoke(null, EventArgs.Empty);

            Assert.Equal(350, _minimapUpdated.Count);
            Assert.Equal(50, _removedChildren.Count);
            Assert.Equal(350, (int)dictCount.GetValue(realDict)!);
            Assert.Equal(3, _disposes);
        }
        finally
        {
            _minimapObjects = null;
            _minimapUpdated = null;
            _removedChildren = null;
            _minimapThrowOnWidget = null;
            patch.UnpatchAll(TestId + ".minimap");
            spy.UnpatchAll(TestId + ".minimap.spy");
        }
    }

    [Fact]
    public void MinimapKeySetHelperCopiesKeysWithZeroWarmAllocations()
    {
        var dict = new Dictionary<ObjectIndicatorSource, object>();
        for (int i = 0; i < 16; i++)
        {
            dict[(ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource))] = new object();
        }

        // Warm pool capacity and JIT.
        for (int i = 0; i < 8; i++)
        {
            using TempHashSet<ObjectIndicatorSource> warm = LargeMapHudOptimizations.AllocKeySet(dict.Keys);
            Assert.Equal(dict.Count, warm.Count);
            foreach (ObjectIndicatorSource key in dict.Keys)
            {
                Assert.Contains(key, warm);
            }
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            using TempHashSet<ObjectIndicatorSource> set = LargeMapHudOptimizations.AllocKeySet(dict.Keys);
            if (set.Count != 16)
            {
                Assert.Fail("Unexpected key count");
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void GameGuiUpdateIndicatorsSkipsRemoveAllWhenEmptyAndExpiresWhenNonEmpty()
    {
        var patch = new Harmony(TestId + ".gamegui");
        var spy = new Harmony(TestId + ".gamegui.spy");
        try
        {
            MethodInfo getAllInScene = AccessTools.Method(typeof(ObjectIndicatorSource), nameof(ObjectIndicatorSource.GetAllInScene));
            MethodInfo getSelectionState = AccessTools.Method(typeof(GameGui), nameof(GameGui.GetSelectionState), [typeof(bool)]);
            MethodInfo getGuiRules = AccessTools.PropertyGetter(typeof(GameGui), nameof(GameGui.Rules));
            MethodInfo getScreenRect = AccessTools.PropertyGetter(typeof(Widget), nameof(Widget.ScreenRect));
            MethodInfo getWorldViewRect = AccessTools.PropertyGetter(typeof(SimRoot), nameof(SimRoot.WorldViewRect));
            MethodInfo removeAll = typeof(Halfling.Collections.Algorithms).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m.Name == nameof(Halfling.Collections.Algorithms.RemoveAll) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(typeof(KeyValuePair<ObjectIndicatorSource, Time>));

            foreach (MethodInfo stub in new[] { getAllInScene, getSelectionState, getGuiRules, getScreenRect, getWorldViewRect, removeAll })
            {
                Assert.True(Patcher.TryDisableInlining(stub, out string? err), err);
            }

            MethodInfo seenPredicate = AccessTools.Method(typeof(GameGui), "<UpdateIndicators>b__149_0");
            spy.Patch(seenPredicate, transpiler: new HarmonyMethod(typeof(Patcher), nameof(Patcher.Rejit)));
            spy.Patch(getAllInScene, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(EmptyIndicatorSourcesStub)));
            spy.Patch(getSelectionState, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(NullSelectionStateStub)));
            spy.Patch(getGuiRules, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(GameGuiRulesStub)));
            spy.Patch(getScreenRect, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(ZeroRectStub)));
            spy.Patch(getWorldViewRect, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(ZeroRotRectStub)));
            spy.Patch(removeAll, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(CountRemoveAllStub)));

            patch.Patch(LargeMapHudOptimizations.GameGuiUpdateIndicators,
                transpiler: new HarmonyMethod(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.Transpiler)));

            var gameGui = (GameGui)RuntimeHelpers.GetUninitializedObject(typeof(GameGui));
            var game = (GameRoot)RuntimeHelpers.GetUninitializedObject(typeof(GameRoot));
            var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
            var guiRules = (GameGuiRules)RuntimeHelpers.GetUninitializedObject(typeof(GameGuiRules));
            AccessTools.Field(typeof(GameGuiRules), nameof(GameGuiRules.SeenShipPingDuration)).SetValue(guiRules, 5f);
            _gameGuiRules = guiRules;
            AccessTools.Field(typeof(GameRoot), "<Sim>k__BackingField").SetValue(game, sim);
            AccessTools.Field(typeof(SimRoot), "<LogicalTime>k__BackingField").SetValue(sim, (Time)10f);
            Time simNow = sim.LogicalTime;

            var indicatorsBox = (SimpleBox<ObjectIndicator>)RuntimeHelpers.GetUninitializedObject(typeof(SimpleBox<ObjectIndicator>));
            var boxChildren = (WidgetChildren<ObjectIndicator>)RuntimeHelpers.GetUninitializedObject(typeof(WidgetChildren<ObjectIndicator>));
            AccessTools.Field(typeof(WidgetChildren<ObjectIndicator>), "_children").SetValue(boxChildren, new List<ObjectIndicator>());
            AccessTools.Field(typeof(SimpleBox<ObjectIndicator>), "<Children>k__BackingField").SetValue(indicatorsBox, boxChildren);

            var alreadySeen = new Dictionary<ObjectIndicatorSource, Time>();
            AccessTools.Field(typeof(GameGui), "<Game>k__BackingField").SetValue(gameGui, game);
            AccessTools.Field(typeof(GameGui), "_indicatorsBox").SetValue(gameGui, indicatorsBox);
            AccessTools.Field(typeof(GameGui), "_indicators").SetValue(gameGui, new Dictionary<ObjectIndicatorSource, ObjectIndicator>());
            AccessTools.Field(typeof(GameGui), "_alreadySeenIndicators").SetValue(gameGui, alreadySeen);

            // 1. Empty _alreadySeenIndicators: guard skips delegate allocation + RemoveAll completely.
            _removeAllCalls = 0;
            gameGui.UpdateIndicators();
            Assert.Equal(0, _removeAllCalls);

            // Warm allocation check on idle frames with 0 tracked seen indicators.
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++)
            {
                gameGui.UpdateIndicators();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, _removeAllCalls);
            Assert.InRange(allocated, 0, 256);

            // 2. Non-empty _alreadySeenIndicators: calls RemoveAll and expires only entries older than simNow - 5f.
            var oldSource = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
            var freshSource = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
            alreadySeen[oldSource] = simNow - 6f;
            alreadySeen[freshSource] = simNow - 2f;

            gameGui.UpdateIndicators();
            Assert.Equal(1, _removeAllCalls);
            Assert.False(alreadySeen.ContainsKey(oldSource));
            Assert.True(alreadySeen.ContainsKey(freshSource));
        }
        finally
        {
            _gameGuiRules = null;
            patch.UnpatchAll(TestId + ".gamegui");
            spy.UnpatchAll(TestId + ".gamegui.spy");
        }
    }

    [Fact]
    public void ObjectIndicatorDistanceCacheHandlesExactFloatCultureLanguageAndMalformedFormat()
    {
        var spy = new Harmony(TestId + ".distcache.spy");
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        string? originalLang = Strings.s_curLang;
        try
        {
            LargeMapHudOptimizations.Initialize();
            MethodInfo getText = AccessTools.Method(typeof(Strings), nameof(Strings.GetText), [typeof(string)]);
            Assert.True(Patcher.TryDisableInlining(getText, out string? err), err);
            spy.Patch(getText, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(StringsGetTextStub)));

            var indicator1 = (ObjectIndicator)RuntimeHelpers.GetUninitializedObject(typeof(ObjectIndicator));
            var indicator2 = (ObjectIndicator)RuntimeHelpers.GetUninitializedObject(typeof(ObjectIndicator));

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Strings.s_curLang = "en";
            _fakeFormatText = "{0:0.0} km";

            // 1. Hit returns exact same string reference and allocates 0 bytes on warm calls.
            string first = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.5f);
            Assert.Equal("1.5 km", first);
            string second = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.5f);
            Assert.Same(first, second);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5_000; i++)
            {
                string hit = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.5f);
                Assert.Same(first, hit);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.InRange(allocated, 0, 256);

            // 2. Exact float bits (never rounded): boundary values on opposite sides of rounding boundary produce distinct outputs.
            string below = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.0499f);
            string above = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.0501f);
            Assert.Equal("1.0 km", below);
            Assert.Equal("1.1 km", above);

            // -0.0f vs +0.0f have distinct IEEE-754 bits and must not alias.
            _fakeFormatText = "{0:0.0}";
            string negZero = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", -0.0f);
            string posZero = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", +0.0f);
            Assert.NotSame(negZero, posZero);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, "{0:0.0}", -0.0f), negZero);
            Assert.Equal(string.Format(CultureInfo.CurrentCulture, "{0:0.0}", +0.0f), posZero);

            // 3. Modded / changed format string invalidates cache immediately.
            _fakeFormatText = "{0:0.0000} km";
            string detailed = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.0499f);
            Assert.Equal("1.0499 km", detailed);

            // 4. CultureInfo change invalidates cache immediately.
            _fakeFormatText = "{0:0.0} km";
            string us = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.5f);
            Assert.Equal("1.5 km", us);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            string de = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 1.5f);
            Assert.Equal("1,5 km", de);

            // 5. Strings.s_curLang change invalidates cache even when format & culture match.
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            string enText = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 2.5f);
            Strings.s_curLang = "fr";
            string frText = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 2.5f);
            Assert.Equal("2.5 km", frText);
            Assert.NotSame(enText, frText);

            // 6. Strings.LanguageLoaded event clears cache.
            var languageLoaded = (EventHandler<EventArgs>?)typeof(Strings)
                .GetField(nameof(Strings.LanguageLoaded), BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null);
            Assert.NotNull(languageLoaded);
            string beforeReload = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 3.5f);
            languageLoaded(null, EventArgs.Empty);
            string afterReload = LargeMapHudOptimizations.FormatIndicatorDistance(indicator1, "Hud/IndicatorDistFmt", 3.5f);
            Assert.Equal(beforeReload, afterReload);
            Assert.NotSame(beforeReload, afterReload);

            // 7. Malformed format falls back to raw format string identically to Strings.FormatText.
            _fakeFormatText = "{1} broken";
            Assert.Equal("{1} broken", LargeMapHudOptimizations.FormatIndicatorDistance(indicator2, "Hud/IndicatorDistFmt", 4.0f));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            Strings.s_curLang = originalLang;
            _gameGuiRules = null;
            _fakeFormatText = null;
            LargeMapHudOptimizations.Disable();
            spy.UnpatchAll(TestId + ".distcache.spy");
        }
    }

    [Fact]
    public void ObjectIndicatorUpdatePreservesDistanceClearAndColorUpdates()
    {
        var patch = new Harmony(TestId + ".objind");
        var spy = new Harmony(TestId + ".objind.spy");
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        string? originalLang = Strings.s_curLang;
        try
        {
            LargeMapHudOptimizations.Initialize();
            MethodInfo getText = AccessTools.Method(typeof(Strings), nameof(Strings.GetText), [typeof(string)]);
            MethodInfo getGuiRules = AccessTools.PropertyGetter(typeof(GameGui), nameof(GameGui.Rules));
            MethodInfo adjustLoc = AccessTools.Method(typeof(GameGui), nameof(GameGui.AdjustShipIndicatorLocation));
            MethodInfo setSelfInput = AccessTools.PropertySetter(typeof(Widget), nameof(Widget.SelfInputActive));
            MethodInfo setInputBlock = AccessTools.PropertySetter(typeof(Widget), nameof(Widget.InputBlockMode));
            MethodInfo setScreenRect = AccessTools.PropertySetter(typeof(Widget), nameof(Widget.ScreenRect));
            MethodInfo setCompActive = AccessTools.PropertySetter(typeof(WidgetComponent), nameof(WidgetComponent.SelfActive));
            MethodInfo setToggle = AccessTools.PropertySetter(typeof(SimpleToggle), nameof(SimpleToggle.IsOn));
            MethodInfo getCompActive = AccessTools.PropertyGetter(typeof(WidgetComponent), nameof(WidgetComponent.IsActive));
            MethodInfo setText = AccessTools.PropertySetter(typeof(WidgetTextRenderer), nameof(WidgetTextRenderer.Text));
            MethodInfo setColor = AccessTools.PropertySetter(typeof(WidgetTextRenderer), nameof(WidgetTextRenderer.Color));
            MethodInfo getHeight = AccessTools.PropertyGetter(typeof(Widget), nameof(Widget.Height));
            static MethodInfo Getter(string name) =>
                AccessTools.DeclaredPropertyGetter(typeof(ShipIndicatorSource), name)
                ?? AccessTools.DeclaredPropertyGetter(typeof(ObjectIndicatorSource), name);

            MethodInfo getAllowInteractions = Getter(nameof(ObjectIndicatorSource.AllowInteractions));
            MethodInfo getShowPulse = Getter(nameof(ObjectIndicatorSource.ShowPulse));
            MethodInfo getShowDistance = Getter(nameof(ObjectIndicatorSource.ShowDistance));
            MethodInfo getWorldLoc = Getter(nameof(ObjectIndicatorSource.WorldLocation));
            MethodInfo getWorldRad = Getter(nameof(ObjectIndicatorSource.WorldRadius));
            MethodInfo getTextColor = Getter(nameof(ObjectIndicatorSource.TextColor));
            MethodInfo getHasDefaultIcon = Getter(nameof(ObjectIndicatorSource.HasDefaultIcon));
            MethodInfo getHasCustomIcon = Getter(nameof(ObjectIndicatorSource.HasCustomIcon));

            foreach (MethodInfo stub in new[]
            {
                getText, getGuiRules, adjustLoc, setSelfInput, setInputBlock, setScreenRect, setCompActive, setToggle,
                getCompActive, setText, setColor, getHeight,
                getAllowInteractions, getShowPulse, getShowDistance, getWorldLoc, getWorldRad, getTextColor,
                getHasDefaultIcon, getHasCustomIcon,
            })
            {
                Assert.True(Patcher.TryDisableInlining(stub, out string? err), err);
            }

            spy.Patch(getText, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(StringsGetTextStub)));
            spy.Patch(getGuiRules, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(GameGuiRulesStub)));
            spy.Patch(adjustLoc, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(setSelfInput, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(setInputBlock, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(setScreenRect, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(setCompActive, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(setToggle, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(SkipStub)));
            spy.Patch(getCompActive, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(FalseBoolStub)));
            spy.Patch(setText, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(RecordTextSetStub)));
            spy.Patch(setColor, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(RecordColorSetStub)));
            spy.Patch(getHeight, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(ZeroFloatStub)));
            spy.Patch(getAllowInteractions, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(FalseBoolStub)));
            spy.Patch(getShowPulse, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(FalseBoolStub)));
            spy.Patch(getShowDistance, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(ShowDistanceStub)));
            spy.Patch(getWorldLoc, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(WorldLocationStub)));
            spy.Patch(getWorldRad, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(ZeroFloatStub)));
            spy.Patch(getTextColor, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(TextColorStub)));
            spy.Patch(getHasDefaultIcon, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(FalseBoolStub)));
            spy.Patch(getHasCustomIcon, prefix: new HarmonyMethod(typeof(LargeMapHudOptimizationsTests), nameof(FalseBoolStub)));

            patch.Patch(LargeMapHudOptimizations.ObjectIndicatorUpdate,
                transpiler: new HarmonyMethod(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.Transpiler)));

            var guiRules = (GameGuiRules)RuntimeHelpers.GetUninitializedObject(typeof(GameGuiRules));
            var indRules = (ObjectIndicatorRules)RuntimeHelpers.GetUninitializedObject(typeof(ObjectIndicatorRules));
            AccessTools.Field(typeof(GameGuiRules), nameof(GameGuiRules.ObjectIndicators)).SetValue(guiRules, indRules);
            _gameGuiRules = guiRules;
            var gui = (GameGui)RuntimeHelpers.GetUninitializedObject(typeof(GameGui));
            var scaledRect = (ScaledRectProvider)RuntimeHelpers.GetUninitializedObject(typeof(ScaledRectProvider));
            AccessTools.Field(typeof(ScaledRectProvider), "_srp")
                .SetValue(scaledRect, new SimpleMaxRectProvider(new Rect(0f, 0f, 1000f, 1000f), null, new Vector2(1000f, 1000f)));
            AccessTools.Field(typeof(GuiRoot<LayoutBox>), "_scaledRectProvider").SetValue(gui, scaledRect);

            var indicator = (ObjectIndicator)RuntimeHelpers.GetUninitializedObject(typeof(ObjectIndicator));
            var source = (ShipIndicatorSource)RuntimeHelpers.GetUninitializedObject(typeof(ShipIndicatorSource));
            var distText = (WidgetTextRenderer)RuntimeHelpers.GetUninitializedObject(typeof(WidgetTextRenderer));
            var normalText = (WidgetTextRenderer)RuntimeHelpers.GetUninitializedObject(typeof(WidgetTextRenderer));
            var highlightedText = (WidgetTextRenderer)RuntimeHelpers.GetUninitializedObject(typeof(WidgetTextRenderer));

            AccessTools.Field(typeof(ObjectIndicator), "_gui").SetValue(indicator, gui);
            AccessTools.Field(typeof(ObjectIndicator), "<Source>k__BackingField").SetValue(indicator, source);
            AccessTools.Field(typeof(ObjectIndicator), "_pulse").SetValue(indicator, RuntimeHelpers.GetUninitializedObject(typeof(WidgetDelegatedRenderer)));
            AccessTools.Field(typeof(ObjectIndicator), "_arrow").SetValue(indicator, RuntimeHelpers.GetUninitializedObject(typeof(WidgetDelegatedRenderer)));
            AccessTools.Field(typeof(ObjectIndicator), "_customIcon").SetValue(indicator, RuntimeHelpers.GetUninitializedObject(typeof(WidgetDelegatedRenderer)));
            AccessTools.Field(typeof(ObjectIndicator), "_spriteToggle").SetValue(indicator, RuntimeHelpers.GetUninitializedObject(typeof(SimpleToggle)));
            AccessTools.Field(typeof(ObjectIndicator), "_distanceText").SetValue(indicator, distText);
            AccessTools.Field(typeof(ObjectIndicator), "_normalText").SetValue(indicator, normalText);
            AccessTools.Field(typeof(ObjectIndicator), "_highlightedText").SetValue(indicator, highlightedText);
            AccessTools.Field(typeof(ObjectIndicator), "_textAlign").SetValue(indicator, (byte)1);

            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            Strings.s_curLang = "en";
            _fakeFormatText = "{0:0.0} km";
            _worldLocation = new Vector2(2500f, 0f);
            _showDistance = true;
            _textColor = Color.Red;
            _targetDistanceRenderer = distText;

            Rect guiBounds = new(0f, 0f, 1000f, 1000f);
            RotRect worldBounds = new(0f, 0f, 0f, 0f, Direction.Zero);

            // 1. Off-screen + ShowDistance = true -> sets formatted distance and Red color.
            indicator.Update(new Vector2(2000f, 500f), 32f, guiBounds, worldBounds, isOffScreen: true, gameGuiAllowIndicatorInteractions: false);
            string? firstText = _lastDistanceText;
            Assert.Equal("2.5 km", firstText);
            Assert.Equal(Color.Red, _lastDistanceColor);

            // 2. Same distance + color changed to Green -> text hits cache (same ref), color STILL updates to Green!
            _textColor = Color.Green;
            indicator.Update(new Vector2(2000f, 500f), 32f, guiBounds, worldBounds, isOffScreen: true, gameGuiAllowIndicatorInteractions: false);
            Assert.Same(firstText, _lastDistanceText);
            Assert.Equal(Color.Green, _lastDistanceColor);

            // 3. Off-screen + ShowDistance = false -> clears distance text to "".
            _showDistance = false;
            indicator.Update(new Vector2(2000f, 500f), 32f, guiBounds, worldBounds, isOffScreen: true, gameGuiAllowIndicatorInteractions: false);
            Assert.Equal("", _lastDistanceText);

            // 4. Back to ShowDistance = true (same distance) -> restores cached distance string reference.
            _showDistance = true;
            indicator.Update(new Vector2(2000f, 500f), 32f, guiBounds, worldBounds, isOffScreen: true, gameGuiAllowIndicatorInteractions: false);
            Assert.Same(firstText, _lastDistanceText);

            // 5. On-screen -> clears distance text to "".
            indicator.Update(new Vector2(500f, 500f), 32f, guiBounds, worldBounds, isOffScreen: false, gameGuiAllowIndicatorInteractions: false);
            Assert.Equal("", _lastDistanceText);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            Strings.s_curLang = originalLang;
            _gameGuiRules = null;
            _fakeFormatText = null;
            _targetDistanceRenderer = null;
            _lastDistanceText = null;
            LargeMapHudOptimizations.Disable();
            patch.UnpatchAll(TestId + ".objind");
            spy.UnpatchAll(TestId + ".objind.spy");
        }
    }

    [Fact]
    public void MissionManagerExpirySkipsUntilEarliestPreservesExactTenSecondsAndInvalidates()
    {
        var patch = new Harmony(TestId + ".mission");
        RealTimeClock? prevClock = App.Clock;
        using var testClock = new RealTimeClock();
        try
        {
            App.Clock = testClock;
            var transpiler = new HarmonyMethod(typeof(LargeMapHudOptimizations), nameof(LargeMapHudOptimizations.Transpiler));
            patch.Patch(LargeMapHudOptimizations.MissionExpireCaches, transpiler: transpiler);
            patch.Patch(LargeMapHudOptimizations.MissionClearCaches, transpiler: transpiler);
            patch.Patch(LargeMapHudOptimizations.MissionGetShipAssociation, transpiler: transpiler);
            patch.Patch(LargeMapHudOptimizations.MissionGetPoiAssociation, transpiler: transpiler);
            patch.Patch(LargeMapHudOptimizations.MissionGetNodeAssociation, transpiler: transpiler);

            var manager = new MissionManager((GameRoot)RuntimeHelpers.GetUninitializedObject(typeof(GameRoot)));
            var ship1 = (MetaShip)RuntimeHelpers.GetUninitializedObject(typeof(MetaShip));
            var ship2 = (MetaShip)RuntimeHelpers.GetUninitializedObject(typeof(MetaShip));
            var ship3 = (MetaShip)RuntimeHelpers.GetUninitializedObject(typeof(MetaShip));
            var poi1 = (POIDoodad)RuntimeHelpers.GetUninitializedObject(typeof(POIDoodad));
            var node1 = (MapNode)RuntimeHelpers.GetUninitializedObject(typeof(MapNode));

            // 1. Empty caches: skips immediately without scanning.
            testClock.SetTime(5.0);
            manager.ExpireMissionAssociationCaches();
            Assert.Null(LargeMapHudOptimizations.TryGetMissionExpiryState(manager));

            // 2. Populate all three caches with staggered timestamps via GetMissionAssociation.
            testClock.SetTime(10.0);
            Assert.Equal(MissionAssociation.None, manager.GetMissionAssociation(ship1, out _));
            testClock.SetTime(14.0);
            Assert.Equal(MissionAssociation.None, manager.GetMissionAssociation(poi1, out _));
            testClock.SetTime(18.0);
            Assert.Equal(MissionAssociation.None, manager.GetMissionAssociation(node1, out _));

            LargeMapHudOptimizations.MissionCacheExpiryState state = LargeMapHudOptimizations.TryGetMissionExpiryState(manager)!;
            Assert.NotNull(state);
            Assert.Equal(10.0, state.EarliestLastGetSeconds);
            Assert.Equal(3, state.TrackedCount);
            Assert.Equal(0, state.ScanCount);

            // 3. Before 10s AND at exact t + 10.0 boundary (10.0 < 20.0 - 10f is false): zero scans, all entries kept.
            testClock.SetTime(19.5);
            manager.ExpireMissionAssociationCaches();
            testClock.SetTime(20.0);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(0, state.ScanCount);
            Assert.True(manager._shipAssociationCache.ContainsKey(ship1));
            Assert.True(manager._poiAssociationCache.ContainsKey(poi1));
            Assert.True(manager._nodeAssociationCache.ContainsKey(node1));

            // 4. Just past 10s for ship1 (t = 20.0001): scans once, expires ONLY ship1, tightens earliest to poi1 (14.0).
            testClock.SetTime(20.0001);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(1, state.ScanCount);
            Assert.False(manager._shipAssociationCache.ContainsKey(ship1));
            Assert.True(manager._poiAssociationCache.ContainsKey(poi1));
            Assert.True(manager._nodeAssociationCache.ContainsKey(node1));
            Assert.Equal(14.0, state.EarliestLastGetSeconds);
            Assert.Equal(2, state.TrackedCount);

            // 5. Refresh poi1 via cache HIT at t = 23.0; frames up to t = 24.0 still skip scanning.
            testClock.SetTime(23.0);
            Assert.Equal(MissionAssociation.None, manager.GetMissionAssociation(poi1, out _));
            testClock.SetTime(24.0);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(1, state.ScanCount);

            // 6. At t = 24.0001 (poi1's old expiry): scans once, poi1 survives (refreshed at 23.0), earliest tightens to node1 (18.0).
            testClock.SetTime(24.0001);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(2, state.ScanCount);
            Assert.True(manager._poiAssociationCache.ContainsKey(poi1));
            Assert.True(manager._nodeAssociationCache.ContainsKey(node1));
            Assert.Equal(18.0, state.EarliestLastGetSeconds);
            Assert.Equal(2, state.TrackedCount);

            // 7. Skips through t = 28.0; expires node1 at t = 28.0001; tightens to poi1 (23.0).
            testClock.SetTime(28.0);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(2, state.ScanCount);
            testClock.SetTime(28.0001);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(3, state.ScanCount);
            Assert.False(manager._nodeAssociationCache.ContainsKey(node1));
            Assert.True(manager._poiAssociationCache.ContainsKey(poi1));
            Assert.Equal(23.0, state.EarliestLastGetSeconds);
            Assert.Equal(1, state.TrackedCount);

            // 8. ClearAssociateCaches invalidates earliest so subsequent inserts do not inherit stale timestamps.
            LargeMapHudOptimizations.MissionClearCaches.Invoke(manager, null);
            Assert.Empty(manager._poiAssociationCache);
            Assert.Equal(double.PositiveInfinity, state.EarliestLastGetSeconds);
            Assert.Equal(0, state.TrackedCount);

            testClock.SetTime(30.0);
            Assert.Equal(MissionAssociation.None, manager.GetMissionAssociation(ship2, out _));
            Assert.Equal(30.0, state.EarliestLastGetSeconds);
            testClock.SetTime(40.0);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(3, state.ScanCount);
            Assert.True(manager._shipAssociationCache.ContainsKey(ship2));

            testClock.SetTime(40.0001);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(4, state.ScanCount);
            Assert.False(manager._shipAssociationCache.ContainsKey(ship2));
            Assert.Equal(double.PositiveInfinity, state.EarliestLastGetSeconds);
            Assert.Equal(0, state.TrackedCount);

            // 9. Untracked direct dictionary mutation is caught by count mismatch and still expires accurately.
            manager._shipAssociationCache[ship3] = (null, MissionAssociation.None, 1.0);
            testClock.SetTime(45.0);
            manager.ExpireMissionAssociationCaches();
            Assert.Equal(5, state.ScanCount);
            Assert.False(manager._shipAssociationCache.ContainsKey(ship3));
            Assert.Equal(0, state.TrackedCount);

            // 10. Disable clears tracked states cleanly.
            LargeMapHudOptimizations.Disable();
            Assert.Null(LargeMapHudOptimizations.TryGetMissionExpiryState(manager));
        }
        finally
        {
            App.Clock = prevClock!;
            LargeMapHudOptimizations.Disable();
            patch.UnpatchAll(TestId + ".mission");
        }
    }

    private sealed class RestoreAction(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private static IDisposable CountRecycles<T>(Action warmCctor) where T : class
    {
        warmCctor();
        Deinitializer<T>? prev = ObjectPool<T>.Deinitializer;
        ObjectPool<T>.Deinitializer = obj =>
        {
            _disposes++;
            prev?.Invoke(obj);
        };
        return new RestoreAction(() => ObjectPool<T>.Deinitializer = prev);
    }

    [ThreadStatic] private static int _disposes;
    [ThreadStatic] private static ObjectIndicatorSource[]? _minimapObjects;
    [ThreadStatic] private static List<object>? _minimapUpdated;
    [ThreadStatic] private static List<object>? _removedChildren;
    [ThreadStatic] private static object? _minimapThrowOnWidget;
    [ThreadStatic] private static int _removeAllCalls;
    [ThreadStatic] private static GameGuiRules? _gameGuiRules;
    [ThreadStatic] private static string? _fakeFormatText;
    [ThreadStatic] private static Vector2 _worldLocation;
    [ThreadStatic] private static bool _showDistance;
    [ThreadStatic] private static Color _textColor;
    [ThreadStatic] private static WidgetTextRenderer? _targetDistanceRenderer;
    [ThreadStatic] private static string? _lastDistanceText;
    [ThreadStatic] private static Color _lastDistanceColor;

    public static bool GetMinimapObjectsStub(List<ObjectIndicatorSource> objects)
    {
        if (_minimapObjects != null)
        {
            objects.AddRange(_minimapObjects);
        }
        return false;
    }

    public static bool GetMinimapWorldRectStub(ref RotRect __result)
    {
        __result = new RotRect(0f, 0f, 100f, 100f, Direction.Zero);
        return false;
    }

    public static bool MinimapWidgetUpdateStub(object __instance)
    {
        if (ReferenceEquals(__instance, _minimapThrowOnWidget))
        {
            throw new InvalidOperationException("minimap widget boom");
        }
        _minimapUpdated?.Add(__instance);
        return false;
    }

    public static bool RecordChildRemoveStub(Widget child, ref bool __result)
    {
        _removedChildren?.Add(child);
        __result = true;
        return false;
    }

    public static bool EmptyIndicatorSourcesStub(ref IReadOnlyList<ObjectIndicatorSource> __result)
    {
        __result = Array.Empty<ObjectIndicatorSource>();
        return false;
    }

    public static bool NullSelectionStateStub(ref ISelectionState? __result)
    {
        __result = null;
        return false;
    }

    public static bool ZeroRectStub(ref Rect __result)
    {
        __result = Rect.Zero;
        return false;
    }

    public static bool ZeroRotRectStub(ref RotRect __result)
    {
        __result = new RotRect(0f, 0f, 0f, 0f, Direction.Zero);
        return false;
    }

    public static bool CountRemoveAllStub()
    {
        _removeAllCalls++;
        return true;
    }

    public static bool GameGuiRulesStub(ref GameGuiRules __result)
    {
        __result = _gameGuiRules!;
        return false;
    }

    public static bool StringsGetTextStub(string key, ref string __result)
    {
        __result = _fakeFormatText ?? key;
        return false;
    }

    public static bool ShowDistanceStub(ref bool __result)
    {
        __result = _showDistance;
        return false;
    }

    public static bool WorldLocationStub(ref Vector2 __result)
    {
        __result = _worldLocation;
        return false;
    }

    public static bool TextColorStub(ref Color __result)
    {
        __result = _textColor;
        return false;
    }

    public static bool RecordTextSetStub(WidgetTextRenderer __instance, string value)
    {
        if (ReferenceEquals(__instance, _targetDistanceRenderer))
        {
            _lastDistanceText = value;
        }
        return false;
    }

    public static bool RecordColorSetStub(WidgetTextRenderer __instance, Color value)
    {
        if (ReferenceEquals(__instance, _targetDistanceRenderer))
        {
            _lastDistanceColor = value;
        }
        return false;
    }

    public static bool FalseBoolStub(ref bool __result)
    {
        __result = false;
        return false;
    }

    public static bool ZeroFloatStub(ref float __result)
    {
        __result = 0f;
        return false;
    }

    public static bool SkipStub() => false;
}
