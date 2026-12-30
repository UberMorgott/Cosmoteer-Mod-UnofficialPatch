using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Construction;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Logic;
using Halfling.Geometry;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class RepairOverclockFixTests
{
    private const string TestId = "morgott.unofficialpatch.tests.repairoverclockfix";

    private static readonly FieldInfo PartConstructionIsRepairField = AccessTools.Field(typeof(QueuedPartConstruction), "<IsRepair>k__BackingField")
        ?? throw new MissingFieldException(nameof(QueuedPartConstruction), "<IsRepair>k__BackingField");

    private static readonly FieldInfo DoorConstructionIsRepairField = AccessTools.Field(typeof(QueuedDoorConstruction), "<IsRepair>k__BackingField")
        ?? throw new MissingFieldException(nameof(QueuedDoorConstruction), "<IsRepair>k__BackingField");

    private static readonly MethodInfo OnConstructionChanged = RepairOverclockFix.Target;

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(RepairOverclockFix.IsRequested("0"));
        Assert.True(RepairOverclockFix.IsRequested(null));
        Assert.True(RepairOverclockFix.IsRequested("1"));
        Assert.Single(RepairOverclockFix.Patches);
    }

    [Fact]
    public void TranspilerPinsRealGameIlAndReplacesSingleCall()
    {
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(RepairOverclockFix.Target);
        List<CodeInstruction> patched = RepairOverclockFix.Transpiler(PatchProcessor.GetOriginalInstructions(RepairOverclockFix.Target)).ToList();

        Assert.Equal(original.Count, patched.Count);
        Assert.Equal(1, original.Count(ci => ci.opcode == OpCodes.Callvirt && Equals(ci.operand, RepairOverclockFix.HasAnyNonRepairsQueuedGetter)));
        Assert.Equal(0, patched.Count(ci => Equals(ci.operand, RepairOverclockFix.HasAnyNonRepairsQueuedGetter)));
        Assert.Equal(1, patched.Count(ci => ci.Calls(AccessTools.Method(typeof(RepairOverclockFix), nameof(RepairOverclockFix.HasAnyNonRepairsQueuedForToggle)))));

        int changed = 0;
        for (int i = 0; i < original.Count; i++)
        {
            Assert.Equal(original[i].labels.Count, patched[i].labels.Count);
            Assert.Equal(original[i].blocks.Count, patched[i].blocks.Count);
            if (original[i].opcode != patched[i].opcode || !Equals(original[i].operand, patched[i].operand))
            {
                changed++;
            }
        }

        Assert.Equal(1, changed);
        Assert.False(SharedGenericRetarget.IsShared(RepairOverclockFix.Target));
        Assert.False(SharedGenericRetarget.IsShared(RepairOverclockFix.HasAnyNonRepairsQueuedGetter));
    }

    [Fact]
    public void TranspilerRejectsChangedIl()
    {
        List<CodeInstruction> mutated = PatchProcessor.GetOriginalInstructions(RepairOverclockFix.Target);
        mutated.Insert(0, new CodeInstruction(OpCodes.Nop));

        Assert.Throws<InvalidOperationException>(() => RepairOverclockFix.Transpiler(mutated).ToList());
    }

    [Fact]
    public void RepairOnlyPartAndDoorAdditionsDoNotTripIgnoreRepairsToggle()
    {
        RunPatched(() =>
        {
            (ConstructionManager cm, ShipConstructionToggle ignoreRepairsToggle, ShipConstructionToggle allToggle) = CreateHarness();
            int ignoreRepairsToggleEvents = 0;
            ignoreRepairsToggle.ToggleChanged += (_, _) => ignoreRepairsToggleEvents++;

            // Empty queues -> both false.
            InvokeChanged(ignoreRepairsToggle);
            InvokeChanged(allToggle);
            Assert.False(ignoreRepairsToggle.IsToggleOn);
            Assert.False(allToggle.IsToggleOn);
            Assert.False(cm.HasAnyNonRepairsQueued);

            // Repair-only part addition -> IgnoreRepairs stays false, IgnoreRepairs=false flips true, vanilla getter untouched (true).
            AddPartConstruction(cm, id: 1, isRepair: true);
            InvokeChanged(ignoreRepairsToggle);
            InvokeChanged(allToggle);
            Assert.False(ignoreRepairsToggle.IsToggleOn);
            Assert.True(allToggle.IsToggleOn);
            Assert.True(cm.HasAnyNonRepairsQueued);

            // Add repair-only door addition + in-place part repair -> IgnoreRepairs still false, vanilla getter untouched (true).
            AddDoorConstruction(cm, id: 1, isRepair: true);
            AddPartRepair(cm);
            InvokeChanged(ignoreRepairsToggle);
            InvokeChanged(allToggle);
            Assert.False(ignoreRepairsToggle.IsToggleOn);
            Assert.True(allToggle.IsToggleOn);
            Assert.True(cm.HasAnyNonRepairsQueued);
            Assert.Equal(0, ignoreRepairsToggleEvents);
        });
    }

    [Fact]
    public void RepairOnlyDoorAdditionAloneDoesNotTripIgnoreRepairsToggle()
    {
        RunPatched(() =>
        {
            (ConstructionManager cm, ShipConstructionToggle ignoreRepairsToggle, ShipConstructionToggle allToggle) = CreateHarness();

            AddDoorConstruction(cm, id: 1, isRepair: true);
            InvokeChanged(ignoreRepairsToggle);
            InvokeChanged(allToggle);

            Assert.False(ignoreRepairsToggle.IsToggleOn);
            Assert.True(allToggle.IsToggleOn);
            Assert.True(cm.HasAnyNonRepairsQueued);
        });
    }

    [Fact]
    public void NonRepairPartOrDoorAdditionTripsIgnoreRepairsToggle()
    {
        RunPatched(() =>
        {
            (ConstructionManager cmPart, ShipConstructionToggle partToggle, _) = CreateHarness();
            AddPartConstruction(cmPart, id: 1, isRepair: false);
            InvokeChanged(partToggle);
            Assert.True(partToggle.IsToggleOn);
            Assert.True(cmPart.HasAnyNonRepairsQueued);

            (ConstructionManager cmDoor, ShipConstructionToggle doorToggle, _) = CreateHarness();
            AddDoorConstruction(cmDoor, id: 1, isRepair: false);
            InvokeChanged(doorToggle);
            Assert.True(doorToggle.IsToggleOn);
            Assert.True(cmDoor.HasAnyNonRepairsQueued);
        });
    }

    [Fact]
    public void RepairPlusRemovalTripsIgnoreRepairsToggle()
    {
        RunPatched(() =>
        {
            // Repair addition + part removal (e.g. underlying replacement) -> true.
            (ConstructionManager cmPartRem, ShipConstructionToggle partRemToggle, _) = CreateHarness();
            AddPartConstruction(cmPartRem, id: 1, isRepair: true);
            AddPartDeconstruction(cmPartRem);
            InvokeChanged(partRemToggle);
            Assert.True(partRemToggle.IsToggleOn);
            Assert.True(cmPartRem.HasAnyNonRepairsQueued);

            // Repair addition + door removal -> true.
            (ConstructionManager cmDoorRem, ShipConstructionToggle doorRemToggle, _) = CreateHarness();
            AddDoorConstruction(cmDoorRem, id: 1, isRepair: true);
            AddDoorDeconstruction(cmDoorRem, id: 2);
            InvokeChanged(doorRemToggle);
            Assert.True(doorRemToggle.IsToggleOn);
            Assert.True(cmDoorRem.HasAnyNonRepairsQueued);
        });
    }

    [Fact]
    public void MixedRepairAndNonRepairQueueTripsIgnoreRepairsToggle()
    {
        RunPatched(() =>
        {
            (ConstructionManager cmParts, ShipConstructionToggle partsToggle, _) = CreateHarness();
            AddPartConstruction(cmParts, id: 1, isRepair: true);
            AddPartConstruction(cmParts, id: 2, isRepair: false);
            AddPartConstruction(cmParts, id: 3, isRepair: true);
            InvokeChanged(partsToggle);
            Assert.True(partsToggle.IsToggleOn);

            (ConstructionManager cmDoors, ShipConstructionToggle doorsToggle, _) = CreateHarness();
            AddPartConstruction(cmDoors, id: 1, isRepair: true);
            AddDoorConstruction(cmDoors, id: 1, isRepair: true);
            AddDoorConstruction(cmDoors, id: 2, isRepair: false);
            InvokeChanged(doorsToggle);
            Assert.True(doorsToggle.IsToggleOn);
        });
    }

    [Fact]
    public void IgnoreRepairsFalseRemainsUntouchedForInPlaceRepairs()
    {
        RunPatched(() =>
        {
            (ConstructionManager cm, ShipConstructionToggle ignoreRepairsToggle, ShipConstructionToggle allToggle) = CreateHarness();

            AddPartRepair(cm);
            InvokeChanged(ignoreRepairsToggle);
            InvokeChanged(allToggle);

            Assert.False(ignoreRepairsToggle.IsToggleOn);
            Assert.True(allToggle.IsToggleOn);
            Assert.False(cm.HasAnyNonRepairsQueued);
            Assert.True(cm.HasAnyQueued);
        });
    }

    [Fact]
    public void BulkRepairAllCachesScanAcrossTogglesAndInvalidatesImmediatelyOnMutation()
    {
        RunPatched(() =>
        {
            (ConstructionManager cm, ShipConstructionToggle firstToggle, _) = CreateHarness();
            Ship ship = firstToggle.Part!.Ship!;
            var toggles = new ShipConstructionToggle[100];
            toggles[0] = firstToggle;
            for (int i = 1; i < toggles.Length; i++)
            {
                var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
                part.p_ship = ship;
                var rules = (ShipConstructionToggleRules)RuntimeHelpers.GetUninitializedObject(typeof(ShipConstructionToggleRules));
                rules.IgnoreRepairs = true;
                toggles[i] = new ShipConstructionToggle(rules) { Part = part };
            }

            // Queue 50 repair-only part additions and 10 repair-only door additions.
            for (int i = 0; i < 50; i++) AddPartConstruction(cm, id: i, isRepair: true);
            for (int i = 0; i < 10; i++) AddDoorConstruction(cm, id: i, isRepair: true);

            long scansBefore = RepairOverclockFix.ScanCount;
            foreach (ShipConstructionToggle toggle in toggles)
            {
                InvokeChanged(toggle);
                Assert.False(toggle.IsToggleOn);
            }

            // 100 toggles on the same ship must perform exactly 1 scan!
            Assert.Equal(scansBefore + 1, RepairOverclockFix.ScanCount);

            // Mutate _orderedPartAdds (add non-repair) -> cache invalidates immediately on next check.
            AddPartConstruction(cm, id: 100, isRepair: false);
            InvokeChanged(toggles[0]);
            Assert.True(toggles[0].IsToggleOn);
            Assert.Equal(scansBefore + 2, RepairOverclockFix.ScanCount);

            // Subsequent toggle calls on the unchanged mutated queue hit cache again (0 new scans).
            InvokeChanged(toggles[1]);
            Assert.True(toggles[1].IsToggleOn);
            Assert.Equal(scansBefore + 2, RepairOverclockFix.ScanCount);

            // Remove the non-repair part addition -> cache invalidates immediately and flips back to false!
            QueuedPartConstruction lastPart = cm._orderedPartAdds[^1];
            cm._orderedPartAdds.RemoveAt(cm._orderedPartAdds.Count - 1);
            cm._partAdds.Remove(new PartInfo { Location = new IntVector2(100, 0) });
            Assert.False(lastPart.IsRepair);
            InvokeChanged(toggles[0]);
            Assert.False(toggles[0].IsToggleOn);
            Assert.Equal(scansBefore + 3, RepairOverclockFix.ScanCount);

            // Mutate _orderedDoorAdds (add non-repair door) -> cache invalidates immediately!
            AddDoorConstruction(cm, id: 100, isRepair: false);
            InvokeChanged(toggles[0]);
            Assert.True(toggles[0].IsToggleOn);
            Assert.Equal(scansBefore + 4, RepairOverclockFix.ScanCount);

            // Remove the non-repair door -> cache invalidates immediately!
            cm._orderedDoorAdds.RemoveAt(cm._orderedDoorAdds.Count - 1);
            cm._doorAdds.Remove(new DoorInfo { Location = new DoorLocation(new IntVector2(100, 0), DoorOrientation.Horizontal) });
            InvokeChanged(toggles[0]);
            Assert.False(toggles[0].IsToggleOn);
            Assert.Equal(scansBefore + 5, RepairOverclockFix.ScanCount);

            // Adding a removal short-circuits O(1) without scanning additions.
            AddPartDeconstruction(cm);
            InvokeChanged(toggles[0]);
            Assert.True(toggles[0].IsToggleOn);
            Assert.Equal(scansBefore + 5, RepairOverclockFix.ScanCount);

            // Clearing the removal reuses the valid addition cache with 0 new scans!
            cm._orderedPartRemoves.Clear();
            cm._partRemoves.Clear();
            InvokeChanged(toggles[0]);
            Assert.False(toggles[0].IsToggleOn);
            Assert.Equal(scansBefore + 5, RepairOverclockFix.ScanCount);
        });
    }

    [Fact]
    public void ConstructionManagerHasAnyNonRepairsQueuedRemainsUnpatched()
    {
        RunPatched(() =>
        {
            Assert.Null(Harmony.GetPatchInfo(RepairOverclockFix.HasAnyNonRepairsQueuedGetter));

            (ConstructionManager cm, _, _) = CreateHarness();
            AddPartConstruction(cm, id: 1, isRepair: true);
            Assert.True(cm.HasAnyNonRepairsQueued);
            Assert.False(RepairOverclockFix.HasAnyNonRepairsQueuedForToggle(cm));
        });
    }

    private static void RunPatched(Action test)
    {
        var harmony = new Harmony(TestId);
        try
        {
            harmony.Patch(
                RepairOverclockFix.Target,
                transpiler: new HarmonyMethod(typeof(RepairOverclockFix), nameof(RepairOverclockFix.Transpiler)));
            test();
        }
        finally
        {
            harmony.UnpatchAll(TestId);
        }
    }

    private static void InvokeChanged(ShipConstructionToggle toggle) =>
        OnConstructionChanged.Invoke(toggle, [null, EventArgs.Empty]);

    private static void SetField(object instance, string name, object value) =>
        (AccessTools.Field(instance.GetType(), name) ?? throw new MissingFieldException(instance.GetType().Name, name))
        .SetValue(instance, value);

    private static (ConstructionManager Cm, ShipConstructionToggle IgnoreRepairsToggle, ShipConstructionToggle AllToggle) CreateHarness()
    {
        var cm = (ConstructionManager)RuntimeHelpers.GetUninitializedObject(typeof(ConstructionManager));
        SetField(cm, "_partAdds", new Dictionary<PartInfo, QueuedPartConstruction>());
        SetField(cm, "_orderedPartAdds", new List<QueuedPartConstruction>());
        SetField(cm, "_partRemoves", new Dictionary<Part, QueuedPartDeconstruction>());
        SetField(cm, "_orderedPartRemoves", new List<QueuedPartDeconstruction>());
        SetField(cm, "_doorAdds", new Dictionary<DoorInfo, QueuedDoorConstruction>());
        SetField(cm, "_orderedDoorAdds", new List<QueuedDoorConstruction>());
        SetField(cm, "_doorRemoves", new Dictionary<DoorInfo, QueuedDoorDeconstruction>());
        SetField(cm, "_orderedDoorRemoves", new List<QueuedDoorDeconstruction>());
        SetField(cm, "_partRepairs", new Dictionary<Part, QueuedPartRepair>());
        SetField(cm, "_orderedPartRepairs", new List<QueuedPartRepair>());

        var ship = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        ship.p_constructionManager = cm;

        var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
        part.p_ship = ship;

        var ignoreRepairsRules = (ShipConstructionToggleRules)RuntimeHelpers.GetUninitializedObject(typeof(ShipConstructionToggleRules));
        ignoreRepairsRules.IgnoreRepairs = true;
        var ignoreRepairsToggle = new ShipConstructionToggle(ignoreRepairsRules)
        {
            Part = part,
        };

        var allRules = (ShipConstructionToggleRules)RuntimeHelpers.GetUninitializedObject(typeof(ShipConstructionToggleRules));
        allRules.IgnoreRepairs = false;
        var allToggle = new ShipConstructionToggle(allRules)
        {
            Part = part,
        };

        return (cm, ignoreRepairsToggle, allToggle);
    }

    private static void AddPartConstruction(ConstructionManager cm, int id, bool isRepair)
    {
        var qpc = (QueuedPartConstruction)RuntimeHelpers.GetUninitializedObject(typeof(QueuedPartConstruction));
        PartConstructionIsRepairField.SetValue(qpc, isRepair);
        var key = new PartInfo { Location = new IntVector2(id, 0) };
        cm._partAdds.Add(key, qpc);
        cm._orderedPartAdds.Add(qpc);
    }

    private static void AddDoorConstruction(ConstructionManager cm, int id, bool isRepair)
    {
        var qdc = (QueuedDoorConstruction)RuntimeHelpers.GetUninitializedObject(typeof(QueuedDoorConstruction));
        DoorConstructionIsRepairField.SetValue(qdc, isRepair);
        var key = new DoorInfo { Location = new DoorLocation(new IntVector2(id, 0), DoorOrientation.Horizontal) };
        cm._doorAdds.Add(key, qdc);
        cm._orderedDoorAdds.Add(qdc);
    }

    private static void AddPartDeconstruction(ConstructionManager cm)
    {
        var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
        var qpd = (QueuedPartDeconstruction)RuntimeHelpers.GetUninitializedObject(typeof(QueuedPartDeconstruction));
        cm._partRemoves.Add(part, qpd);
        cm._orderedPartRemoves.Add(qpd);
    }

    private static void AddDoorDeconstruction(ConstructionManager cm, int id)
    {
        var key = new DoorInfo { Location = new DoorLocation(new IntVector2(id, 0), DoorOrientation.Horizontal) };
        var qdd = (QueuedDoorDeconstruction)RuntimeHelpers.GetUninitializedObject(typeof(QueuedDoorDeconstruction));
        cm._doorRemoves.Add(key, qdd);
        cm._orderedDoorRemoves.Add(qdd);
    }

    private static void AddPartRepair(ConstructionManager cm)
    {
        var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
        var qpr = (QueuedPartRepair)RuntimeHelpers.GetUninitializedObject(typeof(QueuedPartRepair));
        cm._partRepairs.Add(part, qpr);
        cm._orderedPartRepairs.Add(qpr);
    }
}
