using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Data;
using Cosmoteer.Game;
using Cosmoteer.Game.Gui.Brushes;
using Cosmoteer.Game.Gui.Build;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.UI;
using Cosmoteer.Ships.Repairs;
using Halfling;
using Halfling.Geometry;
using Halfling.Pooling;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class BlueprintQueryIndexTests
{
    private const string TestId = "morgott.unofficialpatch.tests.blueprintqueryindex";

    private static int _recycledDoorSets;
    private static int _recycledPartMaps;
    private static int _recycledDoorMaps;
    private static int _recycledCountMaps;
    private static int _recycledScopes;

    [Fact]
    public void KillSwitchDisablesOnlyOnZero()
    {
        Assert.False(BlueprintQueryIndex.IsRequested("0"));
        Assert.True(BlueprintQueryIndex.IsRequested(null));
        Assert.True(BlueprintQueryIndex.IsRequested("1"));
        Assert.Equal(BlueprintQueryIndex.Requested ? 5 : 0, BlueprintQueryIndex.Patches.Length);
    }

    [Fact]
    public void NativeContractsAndTargetsArePinnedAndFailClosed()
    {
        BlueprintQueryIndex.ValidateNative();

        foreach ((MethodBase target, _) in BlueprintQueryIndex.AllPatches)
        {
            Assert.False(SharedGenericRetarget.IsShared(target));
            Assert.Empty(Patcher.FindR2RInliners(target));
        }

        // Unmodified IL passes every transpiler cleanly.
        Assert.NotEmpty(BlueprintQueryIndex.CanApplyBlueprintsHook.Transpiler(PatchProcessor.GetOriginalInstructions(BlueprintQueryIndex.CanApplyBlueprintsTarget)));
        Assert.NotEmpty(BlueprintQueryIndex.GetCurrentBlueprintPartAtCellHook.Transpiler(PatchProcessor.GetOriginalInstructions(BlueprintQueryIndex.GetCurrentBlueprintPartAtCellTarget)));
        Assert.NotEmpty(BlueprintQueryIndex.GetCurrentBlueprintDoorAtLocationHook.Transpiler(PatchProcessor.GetOriginalInstructions(BlueprintQueryIndex.GetCurrentBlueprintDoorAtLocationTarget)));
        Assert.NotEmpty(BlueprintQueryIndex.CountBlueprintDoorsHook.Transpiler(PatchProcessor.GetOriginalInstructions(BlueprintQueryIndex.CountBlueprintDoorsTarget)));
        Assert.NotEmpty(BlueprintQueryIndex.CopyPartsHook.Transpiler(PatchProcessor.GetOriginalInstructions(BlueprintQueryIndex.CopyPartsTarget)));

        // Mutating any pinned target IL must throw (fail-closed to vanilla).
        AssertMutatedIlThrows(BlueprintQueryIndex.CanApplyBlueprintsTarget,
            code => _ = BlueprintQueryIndex.CanApplyBlueprintsHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(BlueprintQueryIndex.GetCurrentBlueprintPartAtCellTarget,
            code => _ = BlueprintQueryIndex.GetCurrentBlueprintPartAtCellHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(BlueprintQueryIndex.GetCurrentBlueprintDoorAtLocationTarget,
            code => _ = BlueprintQueryIndex.GetCurrentBlueprintDoorAtLocationHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(BlueprintQueryIndex.CountBlueprintDoorsTarget,
            code => _ = BlueprintQueryIndex.CountBlueprintDoorsHook.Transpiler(code).ToList());
        AssertMutatedIlThrows(BlueprintQueryIndex.CopyPartsTarget,
            code => _ = BlueprintQueryIndex.CopyPartsHook.Transpiler(code).ToList());
    }

    [Fact]
    public void InitializeFailsClosedWhenHooksAreMissing()
    {
        BlueprintQueryIndex.Disable();
        Assert.Throws<InvalidOperationException>(() => BlueprintQueryIndex.InitializeInstalled(TestId + ".missing"));
        Assert.False(BlueprintQueryIndex.Ready);
    }

    [Fact]
    public void GetCurrentBlueprintPartAtCellMatchesVanillaAcrossNormalPhysicalFlipXPrecedenceAndDestroyed()
    {
        ShipRules shipRules = CreateShipRules();
        // Asymmetric part: Size 3x2, PhysicalRect (0,0,2,1).
        // When FlipX=false, rot=0: PhysicalRect at loc (10,10) is (10,10,2,1) -> cells (10,10), (11,10).
        // When FlipX=true,  rot=0: PhysicalRect at loc (10,10) is (11,10,2,1) -> cells (11,10), (12,10).
        PartRules asymRules = CreatePartRules(shipRules, "asym", new IntVector2(3, 2), new IntRect(0, 0, 2, 1), isFlippable: true);
        PartRules boxRules = CreatePartRules(shipRules, "box", new IntVector2(2, 2));
        PartRules smallRules = CreatePartRules(shipRules, "small", new IntVector2(1, 1));

        Ship ship = CreateShip(shipRules);

        // Existing kept part at (0,0)-(1,1)
        BlueprintPart existingKept = AddExistingPart(ship, boxRules, new IntVector2(0, 0), 0, false);
        // Existing removed part at (2,0)-(3,1)
        BlueprintPart existingRemoved = AddExistingPart(ship, boxRules, new IntVector2(2, 0), 0, false);
        // Existing destroyed part at (4,0), also in BlueprintPartsToRemove, with an added part at (4,0)!
        BlueprintPart existingDestroyed = AddExistingPart(ship, smallRules, new IntVector2(4, 0), 0, false);
        AddDestroyedPart(ship, smallRules, new IntVector2(4, 0), 0, false);
        // Existing asymmetric part with FlipX=true at (0,5)
        _ = AddExistingPart(ship, asymRules, new IntVector2(0, 5), 0, true);

        ShipUpdateInfo updateInfo = ShipUpdateInfo.Alloc(ship);
        try
        {
            updateInfo.BlueprintPartsToRemove.Add(existingRemoved);
            updateInfo.BlueprintPartsToRemove.Add(existingDestroyed);

            // Overlapping added parts: one under existingKept (existing must win), one replacing existingRemoved,
            // one under existingDestroyed (nullIfDestroyed=true must still return null!),
            // two overlapping added parts at (2,0) (first in HashSet enumeration must win),
            // and FlipX=false vs FlipX=true asymmetric parts at (10,10) and (20,10) plus rotated at (30,10).
            var addUnderKept = new PartInfo(smallRules, new IntVector2(0, 0), 0, false);
            var addReplaceA = new PartInfo(boxRules, new IntVector2(2, 0), 0, false);
            var addReplaceB = new PartInfo(smallRules, new IntVector2(2, 0), 0, false);
            var addUnderDestroyed = new PartInfo(smallRules, new IntVector2(4, 0), 0, false);
            var addAsymNormal = new PartInfo(asymRules, new IntVector2(10, 10), 0, false);
            var addAsymFlipped = new PartInfo(asymRules, new IntVector2(20, 10), 0, true);
            var addAsymRotFlipped = new PartInfo(asymRules, new IntVector2(30, 10), 1, true);

            updateInfo.BlueprintPartsToAdd.Add(addUnderKept);
            updateInfo.BlueprintPartsToAdd.Add(addReplaceA);
            updateInfo.BlueprintPartsToAdd.Add(addReplaceB);
            updateInfo.BlueprintPartsToAdd.Add(addUnderDestroyed);
            updateInfo.BlueprintPartsToAdd.Add(addAsymNormal);
            updateInfo.BlueprintPartsToAdd.Add(addAsymFlipped);
            updateInfo.BlueprintPartsToAdd.Add(addAsymRotFlipped);

            // Verify FlipX actually changes physical rect on real PartRules.
            Assert.NotEqual(
                asymRules.GetPhysicalRect(new IntVector2(10, 10), 0, false),
                asymRules.GetPhysicalRect(new IntVector2(10, 10), 0, true));

            IntVector2[] probeCells =
            [
                new(0, 0), new(1, 1), // existing kept + overlapping add
                new(2, 0), new(3, 1), // existing removed + overlapping adds A & B
                new(4, 0),            // existing destroyed + removed + add
                new(0, 5), new(1, 5), new(2, 5), new(0, 6), // existing flipped asym
                new(10, 10), new(11, 10), new(12, 10), new(10, 11), new(12, 11), // added asym FlipX=false
                new(20, 10), new(21, 10), new(22, 10), new(20, 11), new(22, 11), // added asym FlipX=true
                new(30, 10), new(31, 10), new(30, 11), new(31, 11), new(30, 12), new(31, 12), // added asym rot=1 FlipX=true
                new(-5, -5), // empty cell
            ];

            // Capture vanilla results (unpatched).
            var vanilla = new Dictionary<(IntVector2 Cell, PartRectType Rect, bool NullIfDestroyed), PartInfo?>();
            foreach (IntVector2 cell in probeCells)
            {
                foreach (PartRectType rectType in new[] { PartRectType.Normal, PartRectType.Physical })
                {
                    foreach (bool nullIfDestroyed in new[] { false, true })
                    {
                        vanilla[(cell, rectType, nullIfDestroyed)] = updateInfo.GetCurrentBlueprintPartAtCell(cell, rectType, nullIfDestroyed);
                    }
                }
            }

            // Sanity-check key precedence invariants on vanilla.
            Assert.Equal((PartInfo)existingKept, vanilla[(new IntVector2(0, 0), PartRectType.Normal, false)]);
            Assert.Null(vanilla[(new IntVector2(4, 0), PartRectType.Normal, true)]);
            Assert.Equal(addUnderDestroyed, vanilla[(new IntVector2(4, 0), PartRectType.Normal, false)]);
            Assert.Equal(addAsymFlipped, vanilla[(new IntVector2(22, 10), PartRectType.Physical, false)]);
            Assert.Null(vanilla[(new IntVector2(20, 10), PartRectType.Physical, false)]);
            Assert.Equal(addAsymFlipped, vanilla[(new IntVector2(20, 10), PartRectType.Normal, false)]);

            // Compare inside active patched scope!
            var harmony = new Harmony(TestId + ".partcell");
            try
            {
                PatchAll(harmony);
                Assert.True(BlueprintQueryIndex.InitializeInstalled(TestId + ".partcell"));

                BlueprintQueryIndex.QueryScope scope = BlueprintQueryIndex.EnterScope(updateInfo);
                try
                {
                    foreach (((IntVector2 cell, PartRectType rectType, bool nullIfDestroyed), PartInfo? expected) in vanilla)
                    {
                        PartInfo? actual = updateInfo.GetCurrentBlueprintPartAtCell(cell, rectType, nullIfDestroyed);
                        Assert.Equal(expected, actual);
                    }

                    // Invalid PartRectType matches vanilla ArgumentOutOfRangeException when BlueprintPartsToAdd is non-empty.
                    Assert.Throws<ArgumentOutOfRangeException>(() =>
                        updateInfo.GetCurrentBlueprintPartAtCell(new IntVector2(-99, -99), (PartRectType)99, false));
                }
                finally
                {
                    BlueprintQueryIndex.ExitScope(scope);
                }

                Assert.False(BlueprintQueryIndex.HasActiveScope);
            }
            finally
            {
                BlueprintQueryIndex.Disable();
                harmony.UnpatchAll(TestId + ".partcell");
            }
        }
        finally
        {
            updateInfo.Release();
        }
    }

    [Fact]
    public void GetCurrentBlueprintDoorAndCountBlueprintDoorsMatchVanilla()
    {
        ShipRules shipRules = CreateShipRules();
        PartRules partRules = CreatePartRules(shipRules, "room", new IntVector2(2, 2), maxDoors: 4);
        DoorRules doorRulesA = CreateDoorRules();
        DoorRules doorRulesB = CreateDoorRules();

        Ship ship = CreateShip(shipRules);
        var centerPart = new PartInfo(partRules, new IntVector2(0, 0), 0, false);

        // Perimeter doors around (0,0)-(2,2):
        // Top:    (0,0,H), (1,0,H)
        // Bottom: (0,2,H), (1,2,H)
        // Left:   (0,0,V), (0,1,V)
        // Right:  (2,0,V), (2,1,V)
        var topKept = new DoorLocation(new IntVector2(0, 0), DoorOrientation.Horizontal);
        var topRemovedAndReplaced = new DoorLocation(new IntVector2(1, 0), DoorOrientation.Horizontal);
        var bottomRemovedOnly = new DoorLocation(new IntVector2(0, 2), DoorOrientation.Horizontal);
        var leftAddedOnly = new DoorLocation(new IntVector2(0, 0), DoorOrientation.Vertical);
        var rightAddedDup = new DoorLocation(new IntVector2(2, 1), DoorOrientation.Vertical);
        var absentLoc = new DoorLocation(new IntVector2(1, 2), DoorOrientation.Horizontal);

        BlueprintDoor existingTop = AddExistingDoor(ship, doorRulesA, topKept);
        BlueprintDoor existingReplaced = AddExistingDoor(ship, doorRulesA, topRemovedAndReplaced);
        BlueprintDoor existingRemoved = AddExistingDoor(ship, doorRulesA, bottomRemovedOnly);

        ShipUpdateInfo updateInfo = ShipUpdateInfo.Alloc(ship);
        try
        {
            updateInfo.BlueprintDoorsToRemove.Add(existingReplaced);
            updateInfo.BlueprintDoorsToRemove.Add(existingRemoved);

            // Adding a door at topKept (existing kept must win!), replacing topRemovedAndReplaced with doorRulesB,
            // adding leftAddedOnly, and adding two different DoorRules at rightAddedDup (first in HashSet order must win).
            updateInfo.BlueprintDoorsToAdd.Add(new DoorInfo(doorRulesB, topKept));
            updateInfo.BlueprintDoorsToAdd.Add(new DoorInfo(doorRulesB, topRemovedAndReplaced));
            updateInfo.BlueprintDoorsToAdd.Add(new DoorInfo(doorRulesA, leftAddedOnly));
            updateInfo.BlueprintDoorsToAdd.Add(new DoorInfo(doorRulesA, rightAddedDup));
            updateInfo.BlueprintDoorsToAdd.Add(new DoorInfo(doorRulesB, rightAddedDup));

            DoorLocation[] probeLocs = [topKept, topRemovedAndReplaced, bottomRemovedOnly, leftAddedOnly, rightAddedDup, absentLoc];

            // Capture vanilla results.
            var vanillaDoors = probeLocs.ToDictionary(loc => loc, loc => updateInfo.GetCurrentBlueprintDoorAtLocation(loc));
            int vanillaCount = InvokeCountBlueprintDoors(updateInfo, centerPart);

            Assert.Equal((DoorInfo)existingTop, vanillaDoors[topKept]);
            Assert.Equal(new DoorInfo(doorRulesB, topRemovedAndReplaced), vanillaDoors[topRemovedAndReplaced]);
            Assert.Null(vanillaDoors[bottomRemovedOnly]);
            Assert.Equal(new DoorInfo(doorRulesA, leftAddedOnly), vanillaDoors[leftAddedOnly]);
            Assert.Null(vanillaDoors[absentLoc]);
            Assert.Equal(4, vanillaCount); // topKept + topRemovedAndReplaced + leftAddedOnly + rightAddedDup

            var harmony = new Harmony(TestId + ".doorquery");
            try
            {
                PatchAll(harmony);
                Assert.True(BlueprintQueryIndex.InitializeInstalled(TestId + ".doorquery"));

                BlueprintQueryIndex.QueryScope scope = BlueprintQueryIndex.EnterScope(updateInfo);
                try
                {
                    foreach ((DoorLocation loc, DoorInfo? expected) in vanillaDoors)
                    {
                        Assert.Equal(expected, updateInfo.GetCurrentBlueprintDoorAtLocation(loc));
                    }
                    // Call CountBlueprintDoors twice to exercise both uncached computation and cached rect hit.
                    Assert.Equal(vanillaCount, InvokeCountBlueprintDoors(updateInfo, centerPart));
                    Assert.Equal(vanillaCount, InvokeCountBlueprintDoors(updateInfo, centerPart));
                }
                finally
                {
                    BlueprintQueryIndex.ExitScope(scope);
                }
            }
            finally
            {
                BlueprintQueryIndex.Disable();
                harmony.UnpatchAll(TestId + ".doorquery");
            }
        }
        finally
        {
            updateInfo.Release();
        }
    }

    [Fact]
    public void CanApplyBlueprintsMatchesVanillaAcrossValidationMatrixAndFlipX()
    {
        ShipRules shipRules = CreateShipRules();
        // Part allowing doors ONLY on its right edge (rules-relative cell (2,0) for 2x1 part):
        // With FlipX=false, rot=0 at (0,0): allows door at x=2 (between (1,0) and (2,0)).
        // With FlipX=true,  rot=0 at (0,0): flipped! allows door at x=0 (between (-1,0) and (0,0)), NOT x=2!
        PartRules oneSidedRules = CreatePartRules(shipRules, "onesided", new IntVector2(2, 1), maxDoors: 2, isFlippable: true, allowedDoorLocations: [new IntVector2(2, 0)]);
        PartRules roomRules = CreatePartRules(shipRules, "room", new IntVector2(1, 1), maxDoors: 2);
        DoorRules doorRules = CreateDoorRules();

        var scenarios = new List<(string Name, Func<(Ship Ship, ShipUpdateInfo Info)> Build, bool Expected)>
        {
            ("ValidAddPartsAndDoor", () =>
            {
                Ship ship = CreateShip(shipRules);
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintPartsToAdd.Add(new PartInfo(oneSidedRules, new IntVector2(0, 0), 0, false));
                info.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(2, 0), 0, false));
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(2, 0), DoorOrientation.Vertical)));
                return (ship, info);
            }, true),

            ("InvalidDoorDisallowedByFlipX", () =>
            {
                Ship ship = CreateShip(shipRules);
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintPartsToAdd.Add(new PartInfo(oneSidedRules, new IntVector2(0, 0), 0, true));
                info.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(2, 0), 0, false));
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(2, 0), DoorOrientation.Vertical)));
                return (ship, info);
            }, false),

            ("ValidDoorAllowedByFlipXOnOppositeSide", () =>
            {
                Ship ship = CreateShip(shipRules);
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintPartsToAdd.Add(new PartInfo(oneSidedRules, new IntVector2(0, 0), 0, true));
                info.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(-1, 0), 0, false));
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(0, 0), DoorOrientation.Vertical)));
                return (ship, info);
            }, true),

            ("InvalidExceedsMaxDoors", () =>
            {
                Ship ship = CreateShip(shipRules);
                _ = AddExistingPart(ship, roomRules, new IntVector2(0, 0), 0, false); // MaxDoors = 2
                _ = AddExistingPart(ship, roomRules, new IntVector2(1, 0), 0, false);
                _ = AddExistingPart(ship, roomRules, new IntVector2(-1, 0), 0, false);
                _ = AddExistingPart(ship, roomRules, new IntVector2(0, 1), 0, false);
                _ = AddExistingDoor(ship, doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical));
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(0, 0), DoorOrientation.Vertical)));
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(0, 1), DoorOrientation.Horizontal)));
                return (ship, info);
            }, false),

            ("ValidAtMaxDoorsAfterRemovingExistingDoor", () =>
            {
                Ship ship = CreateShip(shipRules);
                _ = AddExistingPart(ship, roomRules, new IntVector2(0, 0), 0, false); // MaxDoors = 2
                _ = AddExistingPart(ship, roomRules, new IntVector2(1, 0), 0, false);
                _ = AddExistingPart(ship, roomRules, new IntVector2(-1, 0), 0, false);
                _ = AddExistingPart(ship, roomRules, new IntVector2(0, 1), 0, false);
                BlueprintDoor oldDoor = AddExistingDoor(ship, doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical));
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintDoorsToRemove.Add(oldDoor);
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(0, 0), DoorOrientation.Vertical)));
                info.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(0, 1), DoorOrientation.Horizontal)));
                return (ship, info);
            }, true),

            ("InvalidRemovedPartLeavesOrphanDoor", () =>
            {
                Ship ship = CreateShip(shipRules);
                BlueprintPart partA = AddExistingPart(ship, roomRules, new IntVector2(0, 0), 0, false);
                _ = AddExistingPart(ship, roomRules, new IntVector2(1, 0), 0, false);
                _ = AddExistingDoor(ship, doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical));
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintPartsToRemove.Add(partA);
                return (ship, info);
            }, false),

            ("ValidRemovedPartReplacedKeepingExistingDoor", () =>
            {
                Ship ship = CreateShip(shipRules);
                BlueprintPart partA = AddExistingPart(ship, roomRules, new IntVector2(0, 0), 0, false);
                _ = AddExistingPart(ship, roomRules, new IntVector2(1, 0), 0, false);
                _ = AddExistingDoor(ship, doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical));
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintPartsToRemove.Add(partA);
                info.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(0, 0), 1, false));
                return (ship, info);
            }, true),

            ("InvalidMissingDoorToRemove", () =>
            {
                Ship ship = CreateShip(shipRules);
                ShipUpdateInfo info = ShipUpdateInfo.Alloc(ship);
                info.BlueprintDoorsToRemove.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(5, 5), DoorOrientation.Horizontal)));
                return (ship, info);
            }, false),
        };

        // Run all scenarios unpatched (vanilla) first.
        var vanillaResults = new Dictionary<string, bool>();
        foreach ((string name, Func<(Ship Ship, ShipUpdateInfo Info)> build, bool expected) in scenarios)
        {
            (_, ShipUpdateInfo info) = build();
            try
            {
                bool result = info.CanApplyBlueprints();
                Assert.Equal(expected, result);
                vanillaResults[name] = result;
            }
            finally
            {
                info.Release();
            }
        }

        // Run all scenarios patched and assert exact parity + clean scope unwind.
        var harmony = new Harmony(TestId + ".matrix");
        try
        {
            PatchAll(harmony);
            Assert.True(BlueprintQueryIndex.InitializeInstalled(TestId + ".matrix"));

            foreach ((string name, Func<(Ship Ship, ShipUpdateInfo Info)> build, _) in scenarios)
            {
                (_, ShipUpdateInfo info) = build();
                try
                {
                    Assert.False(BlueprintQueryIndex.HasActiveScope);
                    bool actual = info.CanApplyBlueprints();
                    Assert.False(BlueprintQueryIndex.HasActiveScope);
                    Assert.Equal(vanillaResults[name], actual);
                }
                finally
                {
                    info.Release();
                }
            }
        }
        finally
        {
            BlueprintQueryIndex.Disable();
            harmony.UnpatchAll(TestId + ".matrix");
        }
    }

    [Fact]
    public void OutsideScopeFallsThroughToVanillaNestedScopesIsolateAndExceptionsCleanUp()
    {
        ShipRules shipRules = CreateShipRules();
        PartRules roomRules = CreatePartRules(shipRules, "room", new IntVector2(1, 1), maxDoors: 4);
        DoorRules doorRules = CreateDoorRules();
        Ship ship = CreateShip(shipRules);

        var harmony = new Harmony(TestId + ".scopes");
        using IDisposable scopeSpy = SpyRecycles<BlueprintQueryIndex.QueryScope>(
            () =>
            {
                ShipUpdateInfo warmupInfo = ShipUpdateInfo.Alloc(ship);
                try
                {
                    BlueprintQueryIndex.QueryScope.Alloc(warmupInfo, null).Dispose();
                }
                finally
                {
                    warmupInfo.Release();
                }
            },
            () => _recycledScopes++);
        using IDisposable partMapSpy = SpyRecycles<TempDictionary<IntVector2, PartInfo>>(
            static () => TempDictionary<IntVector2, PartInfo>.Alloc().Dispose(),
            () => _recycledPartMaps++);
        using IDisposable doorMapSpy = SpyRecycles<TempDictionary<DoorLocation, DoorInfo>>(
            static () => TempDictionary<DoorLocation, DoorInfo>.Alloc().Dispose(),
            () => _recycledDoorMaps++);
        using IDisposable countMapSpy = SpyRecycles<TempDictionary<IntRect, int>>(
            static () => TempDictionary<IntRect, int>.Alloc().Dispose(),
            () => _recycledCountMaps++);

        try
        {
            PatchAll(harmony);
            Assert.True(BlueprintQueryIndex.InitializeInstalled(TestId + ".scopes"));

            ShipUpdateInfo infoA = ShipUpdateInfo.Alloc(ship);
            ShipUpdateInfo infoB = ShipUpdateInfo.Alloc(ship);
            try
            {
                // 1. Outside CanApplyBlueprints scope: mutations are seen immediately (vanilla fall-through), no scope active.
                var partAt0 = new PartInfo(roomRules, new IntVector2(0, 0), 0, false);
                var doorAt1 = new DoorInfo(doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical));
                Assert.False(BlueprintQueryIndex.HasActiveScope);
                Assert.Null(infoA.GetCurrentBlueprintPartAtCell(new IntVector2(0, 0)));
                infoA.BlueprintPartsToAdd.Add(partAt0);
                Assert.Equal(partAt0, infoA.GetCurrentBlueprintPartAtCell(new IntVector2(0, 0)));
                Assert.Null(infoA.GetCurrentBlueprintDoorAtLocation(doorAt1.Location));
                infoA.BlueprintDoorsToAdd.Add(doorAt1);
                Assert.Equal(doorAt1, infoA.GetCurrentBlueprintDoorAtLocation(doorAt1.Location));
                Assert.Equal(1, InvokeCountBlueprintDoors(infoA, partAt0));
                Assert.False(BlueprintQueryIndex.HasActiveScope);

                // 2. Nested scopes (infoA outer, infoB inner, and infoA re-entrant): completely isolated & properly unwound.
                var partAt5 = new PartInfo(roomRules, new IntVector2(5, 0), 0, false);
                var partAt6 = new PartInfo(roomRules, new IntVector2(6, 0), 0, false);
                var doorAt6 = new DoorInfo(doorRules, new DoorLocation(new IntVector2(6, 0), DoorOrientation.Vertical));
                infoB.BlueprintPartsToAdd.Add(partAt5);
                infoB.BlueprintPartsToAdd.Add(partAt6);
                infoB.BlueprintDoorsToAdd.Add(doorAt6);

                _recycledScopes = 0;
                _recycledPartMaps = 0;
                _recycledDoorMaps = 0;
                _recycledCountMaps = 0;

                BlueprintQueryIndex.QueryScope outerScope = BlueprintQueryIndex.EnterScope(infoA);
                try
                {
                    Assert.True(BlueprintQueryIndex.HasActiveScope);
                    Assert.Equal(partAt0, infoA.GetCurrentBlueprintPartAtCell(new IntVector2(0, 0)));
                    Assert.Null(infoA.GetCurrentBlueprintPartAtCell(new IntVector2(5, 0)));

                    // Nested real CanApplyBlueprints call on infoB while infoA's scope is open.
                    Assert.True(infoB.CanApplyBlueprints());
                    Assert.Same(outerScope, BlueprintQueryIndex.FindScope(infoA));
                    Assert.Null(BlueprintQueryIndex.FindScope(infoB));
                    Assert.True(BlueprintQueryIndex.HasActiveScope);

                    // Nested re-entrant scope on the SAME ShipUpdateInfo (infoA).
                    BlueprintQueryIndex.QueryScope innerSameScope = BlueprintQueryIndex.EnterScope(infoA);
                    try
                    {
                        Assert.Same(innerSameScope, BlueprintQueryIndex.FindScope(infoA));
                        Assert.Equal(partAt0, infoA.GetCurrentBlueprintPartAtCell(new IntVector2(0, 0)));
                    }
                    finally
                    {
                        BlueprintQueryIndex.ExitScope(innerSameScope);
                    }

                    Assert.Same(outerScope, BlueprintQueryIndex.FindScope(infoA));
                }
                finally
                {
                    BlueprintQueryIndex.ExitScope(outerScope);
                }

                Assert.False(BlueprintQueryIndex.HasActiveScope);
                Assert.True(_recycledScopes >= 3);
                Assert.True(_recycledPartMaps >= 3);
                Assert.True(_recycledDoorMaps >= 1);
                Assert.True(_recycledCountMaps >= 1);

                // 3. Exception inside CanApplyBlueprints still cleans up scope & recycles pooled dicts via Finalizer.
                ShipUpdateInfo brokenInfo = ShipUpdateInfo.Alloc(ship);
                try
                {
                    // Populate one valid door so CanApplyBlueprints reaches BlueprintPartsToAdd/BlueprintDoorsToAdd, then detach ship to trigger InvalidOperationException!
                    brokenInfo.BlueprintDoorsToRemove.Add(doorAt1);
                    SetField(brokenInfo, "p_ship", null);

                    _recycledScopes = 0;
                    Assert.Throws<InvalidOperationException>(() => brokenInfo.CanApplyBlueprints());
                    Assert.False(BlueprintQueryIndex.HasActiveScope);
                    Assert.Equal(1, _recycledScopes);
                }
                finally
                {
                    SetField(brokenInfo, "p_ship", ship);
                    brokenInfo.Release();
                }

                // 4. Exception during BuildAddedPartsIndex recycles the in-progress TempDictionary AND unwinds scope.
                Ship shipForThrow = CreateShip(shipRules);
                BlueprintPart removedForThrow = AddExistingPart(shipForThrow, roomRules, new IntVector2(0, 0), 0, false);
                _ = AddExistingPart(shipForThrow, roomRules, new IntVector2(1, 0), 0, false);
                _ = AddExistingDoor(shipForThrow, doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical));
                ShipUpdateInfo midBuildThrowInfo = ShipUpdateInfo.Alloc(shipForThrow);
                try
                {
                    // Loop 2 (BlueprintPartsToRemove) checks _AllowsDoor on the surviving door -> triggers BuildAddedPartsIndex,
                    // which throws NRE on default(PartInfo) (Rules == null) and must recycle BOTH map and scope!
                    midBuildThrowInfo.BlueprintPartsToRemove.Add(removedForThrow);
                    midBuildThrowInfo.BlueprintPartsToAdd.Add(partAt0);
                    midBuildThrowInfo.BlueprintPartsToAdd.Add(default);

                    _recycledScopes = 0;
                    _recycledPartMaps = 0;
                    Assert.Throws<NullReferenceException>(() => midBuildThrowInfo.CanApplyBlueprints());
                    Assert.False(BlueprintQueryIndex.HasActiveScope);
                    Assert.Equal(1, _recycledScopes);
                    Assert.Equal(1, _recycledPartMaps);
                }
                finally
                {
                    midBuildThrowInfo.Release();
                }

                // 5. Exception AFTER _normalPartsByCell is already built and stored in scope still recycles both on Finalizer.
                ShipUpdateInfo postBuildThrowInfo = ShipUpdateInfo.Alloc(shipForThrow);
                try
                {
                    // Loop 2 builds _normalPartsByCell (valid partAt0 replaces removedForThrow, keeping door valid),
                    // then Loop 3 succeeds, then Loop 4 throws NotSupportedException on invalid DoorOrientation -> Finalizer recycles scope + part map!
                    postBuildThrowInfo.BlueprintPartsToRemove.Add(removedForThrow);
                    postBuildThrowInfo.BlueprintPartsToAdd.Add(partAt0);
                    postBuildThrowInfo.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(0, 0), (DoorOrientation)99)));

                    _recycledScopes = 0;
                    _recycledPartMaps = 0;
                    Assert.Throws<NotSupportedException>(() => postBuildThrowInfo.CanApplyBlueprints());
                    Assert.False(BlueprintQueryIndex.HasActiveScope);
                    Assert.Equal(1, _recycledScopes);
                    Assert.Equal(1, _recycledPartMaps);
                }
                finally
                {
                    postBuildThrowInfo.Release();
                }
            }
            finally
            {
                infoA.Release();
                infoB.Release();
            }
        }
        finally
        {
            BlueprintQueryIndex.Disable();
            harmony.UnpatchAll(TestId + ".scopes");
        }
    }

    [Fact]
    public void PooledShipUpdateInfoReuseNeverRetainsStaleIndicesEvenWithIdenticalCounts()
    {
        ShipRules shipRules = CreateShipRules();
        PartRules roomRules = CreatePartRules(shipRules, "room", new IntVector2(1, 1), maxDoors: 2);
        DoorRules doorRules = CreateDoorRules();
        Ship ship = CreateShip(shipRules);

        var harmony = new Harmony(TestId + ".poolreuse");
        try
        {
            PatchAll(harmony);
            Assert.True(BlueprintQueryIndex.InitializeInstalled(TestId + ".poolreuse"));

            // First lifecycle: 2 adjacent parts at (0,0) and (1,0) + 1 valid door between them -> true.
            ShipUpdateInfo first = ShipUpdateInfo.Alloc(ship);
            first.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(0, 0), 0, false));
            first.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(1, 0), 0, false));
            first.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical)));
            Assert.True(first.CanApplyBlueprints());
            first.Release();

            // Second lifecycle: re-allocate from ObjectPool<ShipUpdateInfo> (same instance!).
            // Put EXACT SAME counts (2 parts, 1 door), but parts are at (10,10) and (11,10) while door is still at (1,0) -> false!
            ShipUpdateInfo second = ShipUpdateInfo.Alloc(ship);
            try
            {
                Assert.Same(first, second);
                second.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(10, 10), 0, false));
                second.BlueprintPartsToAdd.Add(new PartInfo(roomRules, new IntVector2(11, 10), 0, false));
                second.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical)));
                Assert.False(second.CanApplyBlueprints());

                // Third check on the SAME live instance after mutating sets in place (same counts again!): move door to (11,10) -> true!
                second.BlueprintDoorsToAdd.Clear();
                second.BlueprintDoorsToAdd.Add(new DoorInfo(doorRules, new DoorLocation(new IntVector2(11, 10), DoorOrientation.Vertical)));
                Assert.True(second.CanApplyBlueprints());
            }
            finally
            {
                second.Release();
            }
        }
        finally
        {
            BlueprintQueryIndex.Disable();
            harmony.UnpatchAll(TestId + ".poolreuse");
        }
    }

    [Fact]
    public void CopyPartsPreservesExactOrderHandlesDuplicateDoorsAndRecyclesTempHashSet()
    {
        ShipRules shipRules = CreateShipRules();
        ShipRules otherShipRules = CreateShipRules();
        PartRules roomRules = CreatePartRules(shipRules, "room", new IntVector2(1, 1));
        PartRules foreignRules = CreatePartRules(otherShipRules, "foreign", new IntVector2(1, 1));
        DoorRules doorRulesA = CreateDoorRules();
        DoorRules doorRulesB = CreateDoorRules();

        Ship ship = CreateShip(shipRules);
        // 3 adjacent parts in a row: (0,0), (1,0), (2,0) with doors between them AND external doors:
        // Shared door (1,0,V) borders both p0 and p1!
        // Shared door (2,0,V) borders both p1 and p2!
        BlueprintPart p0 = AddExistingPart(ship, roomRules, new IntVector2(0, 0), 0, false);
        BlueprintPart p1 = AddExistingPart(ship, roomRules, new IntVector2(1, 0), 0, false);
        BlueprintPart p2 = AddExistingPart(ship, roomRules, new IntVector2(2, 0), 0, false);

        _ = AddExistingDoor(ship, doorRulesA, new DoorLocation(new IntVector2(0, 0), DoorOrientation.Horizontal));
        _ = AddExistingDoor(ship, doorRulesB, new DoorLocation(new IntVector2(1, 0), DoorOrientation.Vertical)); // shared p0 & p1
        _ = AddExistingDoor(ship, doorRulesA, new DoorLocation(new IntVector2(1, 1), DoorOrientation.Horizontal));
        _ = AddExistingDoor(ship, doorRulesB, new DoorLocation(new IntVector2(2, 0), DoorOrientation.Vertical)); // shared p1 & p2
        _ = AddExistingDoor(ship, doorRulesA, new DoorLocation(new IntVector2(3, 0), DoorOrientation.Vertical));

        var selected = new HashSet<BlueprintPart> { p0, p1, p2 };
        SelectPartsState state = CreateSelectPartsState();

        // Capture vanilla output first.
        state.CopyParts(selected, shipRules, crewAssignments: false, resourceAssignments: false);
        List<PartInfo> vanillaParts = SelectPartsState.s_copiedParts.Select(x => x.Part).ToList();
        List<DoorInfo> vanillaDoors = SelectPartsState.s_copiedDoors.ToList();
        Assert.Equal(3, vanillaParts.Count);
        Assert.Equal(5, vanillaDoors.Count); // 5 unique doors despite 2 shared doors visited twice
        Assert.Same(shipRules, SelectPartsState.s_copiedShipRules);

        var harmony = new Harmony(TestId + ".copyparts");
        using IDisposable doorSetSpy = SpyRecycles<TempHashSet<DoorInfo>>(
            static () => TempHashSet<DoorInfo>.Alloc().Dispose(),
            () => _recycledDoorSets++);
        try
        {
            PatchAll(harmony);
            Assert.True(BlueprintQueryIndex.InitializeInstalled(TestId + ".copyparts"));

            // 1. Normal copy: exact ordered parts, exact ordered doors, TempHashSet recycled!
            SelectPartsState.s_copiedParts.Clear();
            SelectPartsState.s_copiedDoors.Clear();
            SelectPartsState.s_copiedShipRules = null;
            _recycledDoorSets = 0;

            state.CopyParts(selected, shipRules, crewAssignments: false, resourceAssignments: false);

            Assert.Equal(vanillaParts, SelectPartsState.s_copiedParts.Select(x => x.Part).ToList());
            Assert.Equal(vanillaDoors, SelectPartsState.s_copiedDoors);
            Assert.Same(shipRules, SelectPartsState.s_copiedShipRules);
            Assert.Equal(1, _recycledDoorSets);

            // 2. ArgumentNullException guards match vanilla.
            Assert.Equal("parts", Assert.Throws<ArgumentNullException>(() => state.CopyParts(null!, shipRules)).ParamName);
            Assert.Equal("shipRules", Assert.Throws<ArgumentNullException>(() => state.CopyParts(selected, null!)).ParamName);

            // 3. Mid-loop InvalidOperationException still recycles TempHashSet via finally!
            BlueprintPart foreignPart = CreateBlueprintPart(ship, foreignRules, new IntVector2(9, 9), 0, false);
            var mixed = new HashSet<BlueprintPart> { p0, foreignPart };
            _recycledDoorSets = 0;
            Assert.Throws<InvalidOperationException>(() => state.CopyParts(mixed, shipRules, crewAssignments: false, resourceAssignments: false));
            Assert.Equal(1, _recycledDoorSets);
        }
        finally
        {
            SelectPartsState.s_copiedParts.Clear();
            SelectPartsState.s_copiedDoors.Clear();
            SelectPartsState.s_copiedShipRules = null;
            BlueprintQueryIndex.Disable();
            harmony.UnpatchAll(TestId + ".copyparts");
        }
    }

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    private static void PatchAll(Harmony harmony)
    {
        foreach ((MethodBase target, Type patch) in BlueprintQueryIndex.AllPatches)
        {
            HarmonyMethod? prefix = patch.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static) is { } pre ? new HarmonyMethod(pre) : null;
            HarmonyMethod? transpiler = patch.GetMethod("Transpiler", BindingFlags.Public | BindingFlags.Static) is { } tr ? new HarmonyMethod(tr) : null;
            HarmonyMethod? finalizer = patch.GetMethod("Finalizer", BindingFlags.Public | BindingFlags.Static) is { } fin ? new HarmonyMethod(fin) : null;
            harmony.Patch(target, prefix: prefix, transpiler: transpiler, finalizer: finalizer);
        }
    }

    private static void AssertMutatedIlThrows(MethodBase target, Action<List<CodeInstruction>> runTranspiler)
    {
        List<CodeInstruction> mutated = PatchProcessor.GetOriginalInstructions(target);
        mutated.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => runTranspiler(mutated));
    }

    private static int InvokeCountBlueprintDoors(ShipUpdateInfo info, PartInfo part) =>
        (int)BlueprintQueryIndex.CountBlueprintDoorsTarget.Invoke(info, [part])!;

    private static T Shell<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private static void SetField(object target, string fieldName, object? value)
    {
        FieldInfo field = AccessTools.Field(target.GetType(), fieldName)
            ?? throw new MissingFieldException(target.GetType().FullName, fieldName);
        field.SetValue(target, value);
    }

    private static void SetBacking(object target, string propertyName, object? value) =>
        SetField(target, $"<{propertyName}>k__BackingField", value);

    private static ShipRules CreateShipRules()
    {
        ShipRules rules = Shell<ShipRules>();
        SetBacking(rules, nameof(ShipRules.PartsByID), new ReadOnlyDictionary<ID<PartRules>, PartRules>(new Dictionary<ID<PartRules>, PartRules>()));
        return rules;
    }

    private static PartRules CreatePartRules(
        ShipRules shipRules,
        string id,
        IntVector2 size,
        IntRect? physicalRect = null,
        int maxDoors = 8,
        bool isFlippable = false,
        IntVector2[]? allowedDoorLocations = null)
    {
        PartRules rules = Shell<PartRules>();
        rules.ID = new ID<PartRules>(id);
        rules.ShipRules = shipRules;
        rules.Size = size;
        rules.PhysicalRect = physicalRect;
        rules.MaxDoors = maxDoors;
        rules.IsWalled = true;
        rules.IsFlippable = isFlippable;
        rules.IsRotateable = true;
        rules.AllowedDoorLocations = allowedDoorLocations;
        SetField(rules, nameof(PartRules.UIToggleComponentsByID), new Dictionary<ID<PartToggleGuiRules>, PartUIToggleRules>());
        SetField(rules, nameof(PartRules.UIColorComponentsByID), new Dictionary<ID<PartColorGuiRules>, PartUIColorRules>());
        SetField(rules, nameof(PartRules.Components), new List<PartComponentRules>());
        return rules;
    }

    private static DoorRules CreateDoorRules() => Shell<DoorRules>();

    private static Ship CreateShip(ShipRules rules)
    {
        Ship ship = Shell<Ship>();
        SetBacking(ship, nameof(Ship.Rules), rules);

        BlueprintPartsManager blueprintParts = Shell<BlueprintPartsManager>();
        SetField(blueprintParts, "_partsByCell", new Dictionary<IntVector2, BlueprintPart>());
        SetBacking(ship, nameof(Ship.BlueprintParts), blueprintParts);

        BlueprintDoorsManager blueprintDoors = Shell<BlueprintDoorsManager>();
        SetField(blueprintDoors, "_doors", new Dictionary<DoorLocation, BlueprintDoor>());
        SetBacking(ship, nameof(Ship.BlueprintDoors), blueprintDoors);

        DestroyedPartsManager destroyedParts = Shell<DestroyedPartsManager>();
        SetField(destroyedParts, "_partsByCell", new Dictionary<IntVector2, DestroyedPart>());
        SetBacking(ship, nameof(Ship.DestroyedParts), destroyedParts);

        ShipMetadata metadata = Shell<ShipMetadata>();
        SetBacking(metadata, nameof(ShipMetadata.PartControlGroups), new Dictionary<int, HashSet<PartSaveData>>());
        SetBacking(ship, nameof(Ship.Metadata), metadata);

        return ship;
    }

    private static BlueprintPart CreateBlueprintPart(Ship ship, PartRules rules, IntVector2 location, int rotation, bool flipX)
    {
        BlueprintPart part = Shell<BlueprintPart>();
        SetField(part, "p_ship", ship);
        SetBacking(part, nameof(CommonBasePart.Rules), rules);
        SetBacking(part, nameof(CommonBasePart.Location), location);
        SetField(part, "_rotFlip", (rotation & 0x3) | (flipX ? 0x4 : 0));
        return part;
    }

    private static BlueprintPart AddExistingPart(Ship ship, PartRules rules, IntVector2 location, int rotation, bool flipX)
    {
        BlueprintPart part = CreateBlueprintPart(ship, rules, location, rotation, flipX);
        var byCell = (Dictionary<IntVector2, BlueprintPart>)AccessTools.Field(typeof(CommonBasePartsManager<BlueprintPart>), "_partsByCell")!.GetValue(ship.BlueprintParts)!;
        IntRect rect = part.Rect;
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            for (int x = rect.Left; x < rect.Right; x++)
            {
                byCell[new IntVector2(x, y)] = part;
            }
        }
        return part;
    }

    private static void AddDestroyedPart(Ship ship, PartRules rules, IntVector2 location, int rotation, bool flipX)
    {
        DestroyedPart part = Shell<DestroyedPart>();
        SetField(part, "p_ship", ship);
        SetBacking(part, nameof(CommonBasePart.Rules), rules);
        SetBacking(part, nameof(CommonBasePart.Location), location);
        SetField(part, "_rotFlip", (rotation & 0x3) | (flipX ? 0x4 : 0));
        var byCell = (Dictionary<IntVector2, DestroyedPart>)AccessTools.Field(typeof(CommonBasePartsManager<DestroyedPart>), "_partsByCell")!.GetValue(ship.DestroyedParts)!;
        IntRect rect = part.Rect;
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            for (int x = rect.Left; x < rect.Right; x++)
            {
                byCell[new IntVector2(x, y)] = part;
            }
        }
    }

    private static BlueprintDoor AddExistingDoor(Ship ship, DoorRules rules, DoorLocation location)
    {
        BlueprintDoor door = Shell<BlueprintDoor>();
        SetField(door, "p_ship", ship);
        SetBacking(door, nameof(CommonBaseDoor.Rules), rules);
        SetBacking(door, nameof(CommonBaseDoor.Location), location);
        var doors = (Dictionary<DoorLocation, BlueprintDoor>)AccessTools.Field(typeof(CommonBaseDoorsManager<BlueprintDoor, BlueprintPart>), "_doors")!.GetValue(ship.BlueprintDoors)!;
        doors[location] = door;
        return door;
    }

    private static SelectPartsState CreateSelectPartsState()
    {
        SelectPartsState state = Shell<SelectPartsState>();
        SetField(state, "_buildModeProvider", new FakeBuildModeProvider());
        return state;
    }

    private sealed class FakeBuildModeProvider : IBuildModeProvider
    {
        public bool IsEditingBlueprints => true;
        public TileBrush Brush => throw new NotSupportedException();
    }

    private static IDisposable SpyRecycles<T>(Action touchType, Action onRecycle) where T : class
    {
        touchType();
        Deinitializer<T>? previous = ObjectPool<T>.Deinitializer;
        ObjectPool<T>.Deinitializer = item =>
        {
            previous?.Invoke(item);
            onRecycle();
        };
        return new RestoreAction(() => ObjectPool<T>.Deinitializer = previous);
    }

    private sealed class RestoreAction(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
