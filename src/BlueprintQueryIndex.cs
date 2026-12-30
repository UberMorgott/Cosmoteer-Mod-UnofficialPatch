using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Cosmoteer.Game.Gui.Build;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Ships.Parts;
using Halfling.Geometry;
using Halfling.Pooling;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates quadratic blueprint validation and part-copy scans without mutating or caching state on pooled
/// <see cref="ShipUpdateInfo"/> instances:
/// <list type="number">
/// <item>Opens a nested-safe, immutable thread-local <see cref="QueryScope"/> strictly around
/// <see cref="ShipUpdateInfo.CanApplyBlueprints"/> (cleaned up in <c>Finalizer</c>). Inside that scope,
/// <see cref="ShipUpdateInfo.GetCurrentBlueprintPartAtCell"/>,
/// <see cref="ShipUpdateInfo.GetCurrentBlueprintDoorAtLocation"/>, and
/// <see cref="ShipUpdateInfo.CountBlueprintDoors"/> lazily build pooled spatial indices over
/// <see cref="ShipUpdateInfo.BlueprintPartsToAdd"/> (both normal and physical rects, including <c>FlipX</c>) and
/// <see cref="ShipUpdateInfo.BlueprintDoorsToAdd"/> using <c>TryAdd</c> to preserve exact <see cref="HashSet{T}"/>
/// enumeration precedence, while preserving existing/destroyed/removal precedence identically to vanilla. Outside
/// <c>CanApplyBlueprints</c> (including <c>TryAddBlueprintParts</c>), all queries fall through immediately to vanilla.</item>
/// <item>Replaces the linear <c>List&lt;DoorInfo&gt;.Contains</c> membership check in
/// <see cref="SelectPartsState.CopyParts"/> with a pooled <see cref="TempHashSet{T}"/> disposed in <c>finally</c>,
/// keeping the exact original ordered <see cref="SelectPartsState.s_copiedDoors"/> list.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_BLUEPRINT_QUERY_INDEX=0</c>.
/// </summary>
internal static class BlueprintQueryIndex
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_BLUEPRINT_QUERY_INDEX"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string CanApplyBlueprintsIlSha256 = "9CC939107BE84D34EA136277BBECE0D6C451641EDDC9E23AD65CB6C0686590BC";
    private const string GetCurrentBlueprintPartAtCellIlSha256 = "57771204B298894D664ADA6247759922F4A0F2267C4CC37A0B8B72446C22BA33";
    private const string GetCurrentBlueprintDoorAtLocationIlSha256 = "E2AC690178BA3302259DA6C8319B1BEF52F754BA638B1019DED75AAE59BE4189";
    private const string CountBlueprintDoorsIlSha256 = "9834FD0DA095624F430D72A130BB534B68FB0AE468EF3067652C1A4C6E94E70E";
    private const string CopyPartsIlSha256 = "CFCFE93B68B82327ED23B2EACB61CCF7E3FA4131C4E722BD88284A95FF2D2FE5";
    private const string GetAllDoorLocationsForIlSha256 = "2089B46CD700B2AE287EA6BA994EAEFBE3E6C94BBBF065F295F2278964384B01";
    private const string GetAllDoorLocationsForMoveNextIlSha256 = "96749F2DCB6D4723801082D0DA9C4D4C43F1CC6DC1C9569E41409F8FC3AD95CA";

    internal static readonly MethodInfo CanApplyBlueprintsTarget = RequireMethod(
        typeof(ShipUpdateInfo),
        nameof(ShipUpdateInfo.CanApplyBlueprints),
        Type.EmptyTypes);

    internal static readonly MethodInfo GetCurrentBlueprintPartAtCellTarget = RequireMethod(
        typeof(ShipUpdateInfo),
        nameof(ShipUpdateInfo.GetCurrentBlueprintPartAtCell),
        [typeof(IntVector2), typeof(PartRectType), typeof(bool)]);

    internal static readonly MethodInfo GetCurrentBlueprintDoorAtLocationTarget = RequireMethod(
        typeof(ShipUpdateInfo),
        nameof(ShipUpdateInfo.GetCurrentBlueprintDoorAtLocation),
        [typeof(DoorLocation)]);

    internal static readonly MethodInfo CountBlueprintDoorsTarget = RequireMethod(
        typeof(ShipUpdateInfo),
        "CountBlueprintDoors",
        [typeof(PartInfo)]);

    internal static readonly MethodInfo CopyPartsTarget = RequireMethod(
        typeof(SelectPartsState),
        nameof(SelectPartsState.CopyParts),
        [typeof(HashSet<BlueprintPart>), typeof(ShipRules), typeof(bool), typeof(bool)]);

    private static readonly MethodInfo GetAllDoorLocationsForMethod = RequireMethod(
        typeof(DoorsManager),
        nameof(DoorsManager.GetAllDoorLocationsFor),
        [typeof(IntRect)]);

    private static readonly MethodInfo GetAllDoorLocationsForMoveNextMethod = FindIteratorMoveNext(
        typeof(DoorsManager),
        nameof(DoorsManager.GetAllDoorLocationsFor));

    internal static readonly (MethodInfo Target, string IlSha256, string Name)[] PinnedTargets =
    [
        (CanApplyBlueprintsTarget, CanApplyBlueprintsIlSha256, "ShipUpdateInfo.CanApplyBlueprints"),
        (GetCurrentBlueprintPartAtCellTarget, GetCurrentBlueprintPartAtCellIlSha256, "ShipUpdateInfo.GetCurrentBlueprintPartAtCell"),
        (GetCurrentBlueprintDoorAtLocationTarget, GetCurrentBlueprintDoorAtLocationIlSha256, "ShipUpdateInfo.GetCurrentBlueprintDoorAtLocation"),
        (CountBlueprintDoorsTarget, CountBlueprintDoorsIlSha256, "ShipUpdateInfo.CountBlueprintDoors"),
        (CopyPartsTarget, CopyPartsIlSha256, "SelectPartsState.CopyParts"),
    ];

    internal static readonly (MethodInfo Method, string IlSha256, string Name)[] NativeDependencies =
    [
        (GetAllDoorLocationsForMethod, GetAllDoorLocationsForIlSha256, "DoorsManager.GetAllDoorLocationsFor"),
        (GetAllDoorLocationsForMoveNextMethod, GetAllDoorLocationsForMoveNextIlSha256, "DoorsManager.GetAllDoorLocationsFor.MoveNext"),
    ];

    internal static readonly (MethodBase Target, Type Patch)[] AllPatches =
    [
        (CanApplyBlueprintsTarget, typeof(CanApplyBlueprintsHook)),
        (GetCurrentBlueprintPartAtCellTarget, typeof(GetCurrentBlueprintPartAtCellHook)),
        (GetCurrentBlueprintDoorAtLocationTarget, typeof(GetCurrentBlueprintDoorAtLocationHook)),
        (CountBlueprintDoorsTarget, typeof(CountBlueprintDoorsHook)),
        (CopyPartsTarget, typeof(CopyPartsHook)),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? AllPatches : [];

    private static int _ready;
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready;

    [ThreadStatic]
    private static QueryScope? _currentScope;

    internal static bool HasActiveScope => _currentScope != null;

    private static MethodInfo RequireMethod(Type type, string name, Type[] parameterTypes) =>
        type.GetMethod(name, DeclaredAll, null, parameterTypes, null)
        ?? throw new MissingMethodException(type.FullName, name);

    private static MethodInfo FindIteratorMoveNext(Type declaringType, string methodName)
    {
        string prefix = "<" + methodName + ">d__";
        Type? stateMachine = declaringType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .SingleOrDefault(t => t.Name.StartsWith(prefix, StringComparison.Ordinal));
        if (stateMachine == null)
        {
            throw new MissingMemberException(declaringType.FullName, prefix + "*");
        }
        return stateMachine.GetMethod("MoveNext", DeclaredAll, null, Type.EmptyTypes, null)
            ?? throw new MissingMethodException(stateMachine.FullName, "MoveNext");
    }

    /// <summary>Validates every pinned target and native dependency IL hash; throws on any game mismatch.</summary>
    internal static void ValidateNative()
    {
        foreach ((MethodInfo target, string sha256, string name) in PinnedTargets)
        {
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(target), sha256, name);
        }
        foreach ((MethodInfo method, string sha256, string name) in NativeDependencies)
        {
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(method), sha256, name);
        }
    }

    /// <summary>Throws when the game changed or any hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled(Patcher.HarmonyId);

    internal static bool InitializeInstalled(string owner)
    {
        ValidateNative();
        foreach ((MethodBase target, Type patch) in AllPatches)
        {
            Patches? info = Harmony.GetPatchInfo(target);
            bool hasTranspiler = info != null && info.Transpilers.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == patch);
            bool hasPrefix = patch.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static) == null
                || (info != null && info.Prefixes.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == patch));
            bool hasFinalizer = patch.GetMethod("Finalizer", BindingFlags.Public | BindingFlags.Static) == null
                || (info != null && info.Finalizers.Any(p => p.owner == owner && p.PatchMethod.DeclaringType == patch));
            if (!hasTranspiler || !hasPrefix || !hasFinalizer)
            {
                throw new InvalidOperationException($"BlueprintQueryIndex hook missing on {target.DeclaringType?.Name}.{target.Name}");
            }
        }
        Volatile.Write(ref _ready, 1);
        Log.Info("Blueprint query index ready");
        return true;
    }

    /// <summary>Disables indexed fast paths; any in-flight scope still unwinds cleanly through its finalizer.</summary>
    internal static void Disable()
    {
        Volatile.Write(ref _ready, 0);
    }

    // ---- Scoped lazy spatial index for ShipUpdateInfo.CanApplyBlueprints -------------------------------------------

    internal sealed class QueryScope : IDisposable
    {
        static QueryScope()
        {
            ObjectPool<QueryScope>.Allocator = static () => new QueryScope();
        }

        private QueryScope()
        {
        }

        public ShipUpdateInfo Owner = null!;
        public QueryScope? Previous;

        private TempDictionary<IntVector2, PartInfo>? _normalPartsByCell;
        private TempDictionary<IntVector2, PartInfo>? _physicalPartsByCell;
        private TempDictionary<DoorLocation, DoorInfo>? _addedDoorsByLocation;
        private TempDictionary<IntRect, int>? _doorCountsByRect;

        public static QueryScope Alloc(ShipUpdateInfo owner, QueryScope? previous)
        {
            QueryScope scope = ObjectPool<QueryScope>.Alloc();
            scope.Owner = owner;
            scope.Previous = previous;
            return scope;
        }

        public PartInfo? GetCurrentBlueprintPartAtCell(IntVector2 cell, PartRectType rectToCheck, bool nullIfDestroyed)
        {
            BlueprintPart? blueprintPart = Owner.Ship.BlueprintParts[cell, rectToCheck];
            if (blueprintPart != null)
            {
                PartInfo partInfo = blueprintPart;
                if (nullIfDestroyed && Owner.Ship.DestroyedParts.GetExactPart(partInfo.Rules, partInfo.Location, partInfo.Rotation, partInfo.FlipX) != null)
                {
                    return null;
                }
                if (!Owner.BlueprintPartsToRemove.Contains(partInfo))
                {
                    return partInfo;
                }
            }
            return FindAddedPartAtCell(cell, rectToCheck);
        }

        private PartInfo? FindAddedPartAtCell(IntVector2 cell, PartRectType rectToCheck)
        {
            if (Owner.BlueprintPartsToAdd.Count == 0)
            {
                return null;
            }
            TempDictionary<IntVector2, PartInfo> map = rectToCheck switch
            {
                PartRectType.Normal => _normalPartsByCell ??= BuildAddedPartsIndex(PartRectType.Normal),
                PartRectType.Physical => _physicalPartsByCell ??= BuildAddedPartsIndex(PartRectType.Physical),
                _ => throw new ArgumentOutOfRangeException(nameof(rectToCheck), rectToCheck, null),
            };
            return map.TryGetValue(cell, out PartInfo found) ? found : (PartInfo?)null;
        }

        private TempDictionary<IntVector2, PartInfo> BuildAddedPartsIndex(PartRectType rectType)
        {
            TempDictionary<IntVector2, PartInfo> map = TempDictionary<IntVector2, PartInfo>.Alloc();
            try
            {
                foreach (PartInfo item in Owner.BlueprintPartsToAdd)
                {
                    IntRect rect = rectType == PartRectType.Normal
                        ? item.Rules.GetRect(item.Location, item.Rotation)
                        : item.Rules.GetPhysicalRect(item.Location, item.Rotation, item.FlipX);
                    for (int y = rect.Top; y < rect.Bottom; y++)
                    {
                        for (int x = rect.Left; x < rect.Right; x++)
                        {
                            map.TryAdd(new IntVector2(x, y), item);
                        }
                    }
                }
            }
            catch
            {
                map.Dispose();
                throw;
            }
            return map;
        }

        public DoorInfo? GetCurrentBlueprintDoorAtLocation(DoorLocation doorLoc)
        {
            BlueprintDoor? blueprintDoor = Owner.Ship.BlueprintDoors[doorLoc];
            if (blueprintDoor != null)
            {
                DoorInfo doorInfo = blueprintDoor;
                if (!Owner.BlueprintDoorsToRemove.Contains(doorInfo))
                {
                    return doorInfo;
                }
            }
            return FindAddedDoorAtLocation(doorLoc);
        }

        private DoorInfo? FindAddedDoorAtLocation(DoorLocation doorLoc)
        {
            if (Owner.BlueprintDoorsToAdd.Count == 0)
            {
                return null;
            }
            TempDictionary<DoorLocation, DoorInfo> map = _addedDoorsByLocation ??= BuildAddedDoorsIndex();
            return map.TryGetValue(doorLoc, out DoorInfo found) ? found : (DoorInfo?)null;
        }

        private TempDictionary<DoorLocation, DoorInfo> BuildAddedDoorsIndex()
        {
            TempDictionary<DoorLocation, DoorInfo> map = TempDictionary<DoorLocation, DoorInfo>.Alloc();
            try
            {
                foreach (DoorInfo item in Owner.BlueprintDoorsToAdd)
                {
                    map.TryAdd(item.Location, item);
                }
            }
            catch
            {
                map.Dispose();
                throw;
            }
            return map;
        }

        private bool HasCurrentBlueprintDoorAtLocation(DoorLocation doorLoc)
        {
            BlueprintDoor? blueprintDoor = Owner.Ship.BlueprintDoors[doorLoc];
            if (blueprintDoor != null)
            {
                DoorInfo doorInfo = blueprintDoor;
                if (!Owner.BlueprintDoorsToRemove.Contains(doorInfo))
                {
                    return true;
                }
            }
            return FindAddedDoorAtLocation(doorLoc).HasValue;
        }

        public int CountBlueprintDoors(PartInfo part)
        {
            IntRect rect = part.Rect;
            if (_doorCountsByRect != null && _doorCountsByRect.TryGetValue(rect, out int cached))
            {
                return cached;
            }
            int count = 0;
            for (int x = rect.Left; x < rect.Right; x++)
            {
                if (HasCurrentBlueprintDoorAtLocation(new DoorLocation(new IntVector2(x, rect.Top), DoorOrientation.Horizontal)))
                {
                    count++;
                }
                if (HasCurrentBlueprintDoorAtLocation(new DoorLocation(new IntVector2(x, rect.Bottom), DoorOrientation.Horizontal)))
                {
                    count++;
                }
            }
            for (int y = rect.Top; y < rect.Bottom; y++)
            {
                if (HasCurrentBlueprintDoorAtLocation(new DoorLocation(new IntVector2(rect.Left, y), DoorOrientation.Vertical)))
                {
                    count++;
                }
                if (HasCurrentBlueprintDoorAtLocation(new DoorLocation(new IntVector2(rect.Right, y), DoorOrientation.Vertical)))
                {
                    count++;
                }
            }
            (_doorCountsByRect ??= TempDictionary<IntRect, int>.Alloc())[rect] = count;
            return count;
        }

        public void Dispose()
        {
            _normalPartsByCell?.Dispose();
            _normalPartsByCell = null;
            _physicalPartsByCell?.Dispose();
            _physicalPartsByCell = null;
            _addedDoorsByLocation?.Dispose();
            _addedDoorsByLocation = null;
            _doorCountsByRect?.Dispose();
            _doorCountsByRect = null;
            Owner = null!;
            Previous = null;
            ObjectPool<QueryScope>.Recycle(this);
        }
    }

    internal static QueryScope EnterScope(ShipUpdateInfo owner)
    {
        QueryScope scope = QueryScope.Alloc(owner, _currentScope);
        _currentScope = scope;
        return scope;
    }

    internal static void ExitScope(QueryScope scope)
    {
        if (ReferenceEquals(_currentScope, scope))
        {
            _currentScope = scope.Previous;
        }
        else
        {
            QueryScope? current = _currentScope;
            while (current != null)
            {
                if (ReferenceEquals(current.Previous, scope))
                {
                    current.Previous = scope.Previous;
                    break;
                }
                current = current.Previous;
            }
        }
        scope.Dispose();
    }

    internal static QueryScope? FindScope(ShipUpdateInfo owner)
    {
        for (QueryScope? scope = _currentScope; scope != null; scope = scope.Previous)
        {
            if (ReferenceEquals(scope.Owner, owner))
            {
                return scope;
            }
        }
        return null;
    }

    // ---- O(D) SelectPartsState.CopyParts door deduplication --------------------------------------------------------

    internal static void CopyPartsFast(SelectPartsState state, HashSet<BlueprintPart> parts, ShipRules shipRules, bool crewAssignments, bool resourceAssignments)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(shipRules);
        SelectPartsState.s_copiedParts.Clear();
        SelectPartsState.s_copiedDoors.Clear();
        using TempHashSet<DoorInfo> seenDoors = TempHashSet<DoorInfo>.Alloc();
        foreach (BlueprintPart part in parts)
        {
            if (part.Rules.ShipRules != shipRules)
            {
                throw new InvalidOperationException("Copying part with non-matching ship rules.");
            }
            SelectPartsState.s_copiedParts.Add((part, new PartMetadata(part.Ship!, part, parts.Contains, state.IsEditingBlueprints, crewAssignments, resourceAssignments)));
            foreach (BlueprintDoor blueprintDoor in part.GetBlueprintDoors())
            {
                DoorInfo doorInfo = blueprintDoor;
                if (seenDoors.Add(doorInfo))
                {
                    SelectPartsState.s_copiedDoors.Add(doorInfo);
                }
            }
        }
        SelectPartsState.s_copiedShipRules = shipRules;
    }

    // ---- Harmony hooks ---------------------------------------------------------------------------------------------

    internal static class CanApplyBlueprintsHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            ValidateNative();
            return Patcher.RequireIl(instructions, CanApplyBlueprintsIlSha256, "ShipUpdateInfo.CanApplyBlueprints");
        }

        public static void Prefix(ShipUpdateInfo __instance, out QueryScope? __state)
        {
            __state = Active ? EnterScope(__instance) : null;
        }

        public static void Finalizer(QueryScope? __state)
        {
            if (__state != null)
            {
                ExitScope(__state);
            }
        }
    }

    internal static class GetCurrentBlueprintPartAtCellHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, GetCurrentBlueprintPartAtCellIlSha256, "ShipUpdateInfo.GetCurrentBlueprintPartAtCell");

        public static bool Prefix(ShipUpdateInfo __instance, IntVector2 cell, PartRectType rectToCheck, bool nullIfDestroyed, ref PartInfo? __result)
        {
            if (!Active)
            {
                return true;
            }
            QueryScope? scope = FindScope(__instance);
            if (scope == null)
            {
                return true;
            }
            __result = scope.GetCurrentBlueprintPartAtCell(cell, rectToCheck, nullIfDestroyed);
            return false;
        }
    }

    internal static class GetCurrentBlueprintDoorAtLocationHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, GetCurrentBlueprintDoorAtLocationIlSha256, "ShipUpdateInfo.GetCurrentBlueprintDoorAtLocation");

        public static bool Prefix(ShipUpdateInfo __instance, DoorLocation doorLoc, ref DoorInfo? __result)
        {
            if (!Active)
            {
                return true;
            }
            QueryScope? scope = FindScope(__instance);
            if (scope == null)
            {
                return true;
            }
            __result = scope.GetCurrentBlueprintDoorAtLocation(doorLoc);
            return false;
        }
    }

    internal static class CountBlueprintDoorsHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, CountBlueprintDoorsIlSha256, "ShipUpdateInfo.CountBlueprintDoors");

        public static bool Prefix(ShipUpdateInfo __instance, PartInfo part, ref int __result)
        {
            if (!Active)
            {
                return true;
            }
            QueryScope? scope = FindScope(__instance);
            if (scope == null)
            {
                return true;
            }
            __result = scope.CountBlueprintDoors(part);
            return false;
        }
    }

    internal static class CopyPartsHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Patcher.RequireIl(instructions, CopyPartsIlSha256, "SelectPartsState.CopyParts");

        public static bool Prefix(SelectPartsState __instance, HashSet<BlueprintPart> parts, ShipRules shipRules, bool crewAssignments, bool resourceAssignments)
        {
            if (!Active)
            {
                return true;
            }
            CopyPartsFast(__instance, parts, shipRules, crewAssignments, resourceAssignments);
            return false;
        }
    }
}
