using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Construction;
using Cosmoteer.Ships.Doors;
using Cosmoteer.Ships.Parts;
using Halfling;
using Halfling.Geometry;
using Halfling.Pooling;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates hot <c>yield return</c> iterator and temporary-list allocations in contiguity updates, construction flood,
/// ship-split door collection, and Welzl bounding-circle computation:
/// <list type="bullet">
/// <item><c>CommonBaseContiguityManager&lt;TPart&gt;</c> (<c>UpdateContiguity</c>, <c>OnPartRemoving</c>,
/// <c>WillRemainContiguousIfRemoved</c>): reads <c>ContiguousPartsSet._adjacent</c> and <c>_parts</c> directly and scans
/// adjacent cells via <see cref="AdjacentCellsEnumerator"/> in exact vanilla order. Shared generic methods dispatch by
/// runtime type so both <c>StructureContiguityManager</c> (<c>Part</c>) and <c>BlueprintContiguityManager</c>
/// (<c>BlueprintPart</c>) use their own exact <c>TPart</c> instantiation.</item>
/// <item><c>ConstructionManager.RefreshUnderlyingPartRemoves</c>: replaces <c>IntRect.GetEnumerator</c>,
/// <c>GetAdjacentCellsWithAdjacency</c> and comparer closure with stack loops, <see cref="AdjacentCellsEnumerator"/> and a
/// pooled comparer.</item>
/// <item><c>StructureContiguityManager.SplitIntoNewShips</c>: replaces <c>tempList3.AddRange(part.GetDoors())</c> with
/// <see cref="AddPartDoors"/> (exact <c>DoorsManager.GetAllDoorLocationsFor</c> order, zero iterators).</item>
/// <item><c>Circle.BoundPoints(IEnumerable&lt;Vector2&gt;, float)</c>: passes <c>(list, count)</c> instead of allocating
/// <c>List.GetRange</c> copies and a <c>TrueForAll</c> closure, preserving bit-identical floating-point operation order.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_CONTIGUITY_ALLOC=0</c>.
/// </summary>
internal static class ContiguityAlloc
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_CONTIGUITY_ALLOC"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string UpdateContiguityIlSha256 = "872233A2343A1257E9FCECE2F3DAE084B453EF5BC9D31BFF6C13B798B80CC65D";
    private const string ProcessPartsIlSha256 = "39C99D69DBC51F42120520D09D9DC7D07B0DA0967D59B10783834AA944B8EF5C";
    private const string CombineSetsIlSha256 = "EF69AC5AAD7351132EAD96F9BB9CC8471953397C71313E3543EADAEB6B4D8D17";
    private const string OnPartRemovingIlSha256 = "8B16B3DEB814EB966DD842757C53DE7F8B5960F9C5B74D7B76EDF5F2EDA58954";
    private const string WillRemainIlSha256 = "40F73E18F2439BADA130B029E67375D4F102E1119194E1D031B2BFC18F1E0332";
    private const string TestNearbyIlSha256 = "33A3C131BF2265FDD0BA5200E3A0C2F175992C1B3CFD6E17717340317790027C";
    private const string RefreshUnderlyingIlSha256 = "8BF9108C19A497B74E0EFFA5982047DD8AFC1460A368576DE30FB1A699D63B97";
    private const string SplitIntoNewShipsIlSha256 = "8ACA496607691DF5CB414360C24145D599D3AE781D3C965CBEC31665CFDF04EB";
    private const string BoundPointsIlSha256 = "08CA908EE0A2E2D20443D45AA1BE6E905516B8120F5449F27F4B191C7A519189";
    private const string MakeDiameterIlSha256 = "C61BC2F893FCC6CF0FFECEB3ACCDF8248C6C55AFFDEB4A8A94A5D41F853BD768";
    private const string MakeCircumcircleIlSha256 = "138EC7C30D2FE55228CC6F53820F97CF56955D4F9D4A5F0D28BB659414BF0451";
    private const string MakeCircleOneIlSha256 = "3A3B066558356166B0FC6C50A59AEFE0EDE4C532071E921705382CCB49211EAF";
    private const string MakeCircleTwoIlSha256 = "4660976AC4473F9121A98AE90EE9C9F0827FCA488C06FABBFD5EC618CC9B8FC3";
    private const string ContainsEpsilonIlSha256 = "A4B74A8F66F976ABC856F53E97CC13186D3D02283EA7A801295235B1F9262011";

    internal static readonly MethodInfo UpdateContiguityTarget = AccessTools.Method(typeof(CommonBaseContiguityManager<Part>), nameof(CommonBaseContiguityManager<Part>.UpdateContiguity))
        ?? throw new MissingMethodException(nameof(CommonBaseContiguityManager<Part>), nameof(CommonBaseContiguityManager<Part>.UpdateContiguity));

    internal static readonly MethodInfo OnPartRemovingTarget = AccessTools.Method(typeof(CommonBaseContiguityManager<Part>), "OnPartRemoving", [typeof(object), typeof(PartRemovalArgs<Part>)])
        ?? throw new MissingMethodException(nameof(CommonBaseContiguityManager<Part>), "OnPartRemoving");

    internal static readonly MethodInfo WillRemainTarget = AccessTools.Method(typeof(CommonBaseContiguityManager<Part>), nameof(CommonBaseContiguityManager<Part>.WillRemainContiguousIfRemoved), [typeof(Part)])
        ?? throw new MissingMethodException(nameof(CommonBaseContiguityManager<Part>), nameof(CommonBaseContiguityManager<Part>.WillRemainContiguousIfRemoved));

    internal static readonly MethodInfo RefreshUnderlyingTarget = AccessTools.Method(typeof(ConstructionManager), "RefreshUnderlyingPartRemoves", [typeof(IntRect)])
        ?? throw new MissingMethodException(nameof(ConstructionManager), "RefreshUnderlyingPartRemoves");

    internal static readonly MethodInfo SplitIntoNewShipsTarget = AccessTools.Method(typeof(StructureContiguityManager), "SplitIntoNewShips")
        ?? throw new MissingMethodException(nameof(StructureContiguityManager), "SplitIntoNewShips");

    internal static readonly MethodInfo BoundPointsTarget = AccessTools.Method(typeof(Circle), nameof(Circle.BoundPoints), [typeof(IEnumerable<Vector2>), typeof(float)])
        ?? throw new MissingMethodException(nameof(Circle), nameof(Circle.BoundPoints));

    internal static readonly MethodInfo PartGetDoors = AccessTools.Method(typeof(Part), nameof(Part.GetDoors))
        ?? throw new MissingMethodException(nameof(Part), nameof(Part.GetDoors));

    private static readonly MethodInfo ListDoorAddRange = AccessTools.Method(typeof(List<Door>), nameof(List<Door>.AddRange), [typeof(IEnumerable<Door>)])
        ?? throw new MissingMethodException(nameof(List<Door>), nameof(List<Door>.AddRange));

    private static readonly MethodInfo ProcessPartsMethod = AccessTools.Method(typeof(CommonBaseContiguityManager<Part>), "ProcessPartsNeedingSets")
        ?? throw new MissingMethodException(nameof(CommonBaseContiguityManager<Part>), "ProcessPartsNeedingSets");

    private static readonly MethodInfo CombineSetsMethod = AccessTools.Method(typeof(CommonBaseContiguityManager<Part>), "CombineSets")
        ?? throw new MissingMethodException(nameof(CommonBaseContiguityManager<Part>), "CombineSets");

    private static readonly MethodInfo TestNearbyMethod = typeof(CommonBaseContiguityManager<Part>).GetMethods(DeclaredAll)
        .SingleOrDefault(m => m.Name == "<WillRemainContiguousIfRemoved>g___TestNearby|38_0")
        ?? throw new MissingMethodException(nameof(CommonBaseContiguityManager<Part>), "<WillRemainContiguousIfRemoved>g___TestNearby|38_0");

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? [
            (UpdateContiguityTarget, typeof(UpdateContiguityHook)),
            (OnPartRemovingTarget, typeof(OnPartRemovingHook)),
            (WillRemainTarget, typeof(WillRemainHook)),
            (RefreshUnderlyingTarget, typeof(RefreshUnderlyingHook)),
            (SplitIntoNewShipsTarget, typeof(SplitDoorsHook)),
            (BoundPointsTarget, typeof(BoundPointsHook)),
        ]
        : [];

    // ---- Hooks -------------------------------------------------------------------------------------------------------

    internal static class UpdateContiguityHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, UpdateContiguityIlSha256, "CommonBaseContiguityManager.UpdateContiguity");
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(ProcessPartsMethod), ProcessPartsIlSha256, "CommonBaseContiguityManager.ProcessPartsNeedingSets");
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(CombineSetsMethod), CombineSetsIlSha256, "CommonBaseContiguityManager.CombineSets");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ContiguityAlloc), nameof(UpdateContiguity))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    internal static class OnPartRemovingHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, OnPartRemovingIlSha256, "CommonBaseContiguityManager.OnPartRemoving");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ContiguityAlloc), nameof(OnPartRemoving))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    internal static class WillRemainHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, WillRemainIlSha256, "CommonBaseContiguityManager.WillRemainContiguousIfRemoved");
            _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(TestNearbyMethod), TestNearbyIlSha256, "CommonBaseContiguityManager._TestNearby");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ContiguityAlloc), nameof(WillRemainContiguousIfRemoved))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    internal static class RefreshUnderlyingHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, RefreshUnderlyingIlSha256, "ConstructionManager.RefreshUnderlyingPartRemoves");
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ContiguityAlloc), nameof(RefreshUnderlyingPartRemoves))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    internal static class SplitDoorsHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = Patcher.RequireIl(instructions, SplitIntoNewShipsIlSha256, "StructureContiguityManager.SplitIntoNewShips");
            int sites = 0;
            MethodInfo addPartDoors = AccessTools.Method(typeof(ContiguityAlloc), nameof(AddPartDoors));
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (!code[i].Calls(PartGetDoors)) continue;
                if (!code[i + 1].Calls(ListDoorAddRange) || code[i].labels.Count != 0 || code[i].blocks.Count != 0
                    || code[i + 1].labels.Count != 0 || code[i + 1].blocks.Count != 0)
                {
                    throw new InvalidOperationException("StructureContiguityManager.SplitIntoNewShips: unexpected GetDoors call shape");
                }
                code[i].opcode = OpCodes.Call;
                code[i].operand = addPartDoors;
                code[i + 1].opcode = OpCodes.Nop;
                code[i + 1].operand = null;
                sites++;
            }
            if (sites != 1) throw new InvalidOperationException($"StructureContiguityManager.SplitIntoNewShips: {sites} GetDoors sites, expected 1");
            return code;
        }
    }

    internal static class BoundPointsHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, BoundPointsIlSha256, "Circle.BoundPoints");
            PinCircleHelpers();
            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ContiguityAlloc), nameof(BoundPoints))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }
    }

    private static void PinCircleHelpers()
    {
        MethodInfo makeDiameter = typeof(Circle).GetMethod("<BoundPoints>g___MakeDiameter|103_2", DeclaredAll)
            ?? throw new MissingMethodException(nameof(Circle), "<BoundPoints>g___MakeDiameter|103_2");
        MethodInfo makeCircum = typeof(Circle).GetMethod("<BoundPoints>g___MakeCircumcircle|103_3", DeclaredAll)
            ?? throw new MissingMethodException(nameof(Circle), "<BoundPoints>g___MakeCircumcircle|103_3");
        Type display = typeof(Circle).GetNestedType("<>c__DisplayClass103_0", DeclaredAll)
            ?? throw new MissingMemberException(nameof(Circle), "<>c__DisplayClass103_0");
        MethodInfo makeOne = display.GetMethod("<BoundPoints>g___MakeCircleOnePoint|0", DeclaredAll)
            ?? throw new MissingMethodException(display.Name, "<BoundPoints>g___MakeCircleOnePoint|0");
        MethodInfo makeTwo = display.GetMethod("<BoundPoints>g___MakeCircleTwoPoints|1", DeclaredAll)
            ?? throw new MissingMethodException(display.Name, "<BoundPoints>g___MakeCircleTwoPoints|1");
        MethodInfo containsEps = display.GetMethod("<BoundPoints>g___ContainsEpsilon|4", DeclaredAll)
            ?? throw new MissingMethodException(display.Name, "<BoundPoints>g___ContainsEpsilon|4");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(makeDiameter), MakeDiameterIlSha256, "Circle._MakeDiameter");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(makeCircum), MakeCircumcircleIlSha256, "Circle._MakeCircumcircle");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(makeOne), MakeCircleOneIlSha256, "Circle._MakeCircleOnePoint");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(makeTwo), MakeCircleTwoIlSha256, "Circle._MakeCircleTwoPoints");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(containsEps), ContainsEpsilonIlSha256, "Circle._ContainsEpsilon");
    }

    // ---- Zero-alloc adjacent cells enumerator ------------------------------------------------------------------------

    /// <summary>
    /// Stack-allocated enumerator emitting the exact same <c>(Cell, Adjacency)</c> sequence as
    /// <c>Extensions.GetAdjacentCellsWithAdjacency(IntRect, AdjacencyFlags)</c>.
    /// </summary>
    internal ref struct AdjacentCellsEnumerator
    {
        private readonly IntRect _rect;
        private readonly AdjacencyFlags _adjacency;
        private int _stage;
        private int _index;

        public (IntVector2 Cell, AdjacencyFlags Adjacency) Current { get; private set; }

        internal AdjacentCellsEnumerator(IntRect rect, AdjacencyFlags adjacency)
        {
            _rect = rect;
            _adjacency = adjacency;
            _stage = 0;
            _index = 0;
            Current = default;
        }

        public AdjacentCellsEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            while (true)
            {
                switch (_stage)
                {
                    case 0:
                        _stage = 1;
                        _index = _rect.Left;
                        if ((_adjacency & AdjacencyFlags.TopLeft) != AdjacencyFlags.None)
                        {
                            Current = (new IntVector2(_rect.Left - 1, _rect.Top - 1), AdjacencyFlags.TopLeft);
                            return true;
                        }
                        continue;
                    case 1:
                        if ((_adjacency & AdjacencyFlags.Top) != AdjacencyFlags.None && _index < _rect.Right)
                        {
                            Current = (new IntVector2(_index++, _rect.Top - 1), AdjacencyFlags.Top);
                            return true;
                        }
                        _stage = 2;
                        continue;
                    case 2:
                        _stage = 3;
                        _index = _rect.Top;
                        if ((_adjacency & AdjacencyFlags.TopRight) != AdjacencyFlags.None)
                        {
                            Current = (new IntVector2(_rect.Right, _rect.Top - 1), AdjacencyFlags.TopRight);
                            return true;
                        }
                        continue;
                    case 3:
                        if ((_adjacency & AdjacencyFlags.Right) != AdjacencyFlags.None && _index < _rect.Bottom)
                        {
                            Current = (new IntVector2(_rect.Right, _index++), AdjacencyFlags.Right);
                            return true;
                        }
                        _stage = 4;
                        continue;
                    case 4:
                        _stage = 5;
                        _index = _rect.Right - 1;
                        if ((_adjacency & AdjacencyFlags.BottomRight) != AdjacencyFlags.None)
                        {
                            Current = (new IntVector2(_rect.Right, _rect.Bottom), AdjacencyFlags.BottomRight);
                            return true;
                        }
                        continue;
                    case 5:
                        if ((_adjacency & AdjacencyFlags.Bottom) != AdjacencyFlags.None && _index >= _rect.Left)
                        {
                            Current = (new IntVector2(_index--, _rect.Bottom), AdjacencyFlags.Bottom);
                            return true;
                        }
                        _stage = 6;
                        continue;
                    case 6:
                        _stage = 7;
                        _index = _rect.Bottom - 1;
                        if ((_adjacency & AdjacencyFlags.BottomLeft) != AdjacencyFlags.None)
                        {
                            Current = (new IntVector2(_rect.Left - 1, _rect.Bottom), AdjacencyFlags.BottomLeft);
                            return true;
                        }
                        continue;
                    case 7:
                        if ((_adjacency & AdjacencyFlags.Left) != AdjacencyFlags.None && _index >= _rect.Top)
                        {
                            Current = (new IntVector2(_rect.Left - 1, _index--), AdjacencyFlags.Left);
                            return true;
                        }
                        _stage = 8;
                        return false;
                    default:
                        return false;
                }
            }
        }
    }

    // ---- CommonBaseContiguityManager<TPart> --------------------------------------------------------------------------

    private static Type ContiguityPartType(object instance)
    {
        for (Type? t = instance.GetType(); t != null; t = t.BaseType)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(CommonBaseContiguityManager<>))
            {
                return t.GetGenericArguments()[0];
            }
        }
        throw new InvalidOperationException("Unexpected contiguity manager type: " + instance.GetType().FullName);
    }

    private static void InvokeGeneric(string methodName, Type partType, object?[] args)
    {
        try
        {
            typeof(ContiguityAlloc).GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(partType).Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    // NoInlining is mandatory: Harmony's shared-generic detour has static parameter type CommonBaseContiguityManager<Part>;
    // inlining lets RyuJIT constant-fold `instance is CommonBaseContiguityManager<Part>` to true and break BlueprintPart.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void UpdateContiguity(object instance)
    {
        if (instance is CommonBaseContiguityManager<Part> parts) UpdateContiguityCore(parts);
        else if (instance is CommonBaseContiguityManager<BlueprintPart> blueprints) UpdateContiguityCore(blueprints);
        else InvokeGeneric(nameof(UpdateContiguityCore), ContiguityPartType(instance), [instance]);
    }

    internal static void UpdateContiguityCore<TPart>(CommonBaseContiguityManager<TPart> mgr) where TPart : CommonBasePart
    {
        if (!mgr._checkContiguity) return;
        mgr._checkContiguity = false;
        ProcessPartsNeedingSetsCore(mgr);
        mgr.IsContiguous = true;
        List<ContiguousPartsSet<TPart>> sets = mgr._contiguitySets;
        using TempQueue<ContiguousPartsSet<TPart>> pending = TempQueue<ContiguousPartsSet<TPart>>.Alloc();
        using TempQueue<ContiguousPartsSet<TPart>> frontier = TempQueue<ContiguousPartsSet<TPart>>.Alloc();
        using TempHashSet<ContiguousPartsSet<TPart>> visited = TempHashSet<ContiguousPartsSet<TPart>>.Alloc();
        for (int i = 0; i < sets.Count; i++) pending.Enqueue(sets[i]);
        int contiguityNum = 0;
        while (pending.Count > 0)
        {
            ContiguousPartsSet<TPart>? root = pending.Dequeue();
            while (root != null && visited.Contains(root))
            {
                root = pending.Count > 0 ? pending.Dequeue() : null;
            }
            if (root != null)
            {
                frontier.Enqueue(root);
                if (contiguityNum > 0) mgr.IsContiguous = false;
            }
            while (frontier.Count > 0)
            {
                ContiguousPartsSet<TPart> current = frontier.Dequeue();
                if (!visited.Add(current)) continue;
                ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)current).SetContiguityNumber(contiguityNum);
                foreach (ContiguousPartsSet<TPart> adjacent in current._adjacent)
                {
                    frontier.Enqueue(adjacent);
                }
            }
            contiguityNum++;
        }
        if (!mgr.IsContiguous)
        {
            int maxPriority = 0;
            using TempDictionary<int, (int, int)> totals = TempDictionary<int, (int, int)>.Alloc();
            for (int i = 0; i < sets.Count; i++)
            {
                ContiguousPartsSet<TPart> s = sets[i];
                totals.TryGetValue(s.ContiguityNumber, out (int Area, int Priority) v);
                v.Area += s.TotalArea;
                v.Priority = Mathx.Max(v.Priority, s.ContiguityOriginPriority);
                maxPriority = Mathx.Max(maxPriority, s.ContiguityOriginPriority);
                totals[s.ContiguityNumber] = v;
            }
            int bestNum = -1;
            int bestArea = int.MinValue;
            foreach (KeyValuePair<int, (int, int)> kv in totals)
            {
                int key = kv.Key;
                (int area, int priority) = kv.Value;
                if (priority >= maxPriority && (area > bestArea || (area == bestArea && key < bestNum)))
                {
                    bestNum = key;
                    bestArea = area;
                }
            }
            mgr.OriginContiguityNumber = bestNum;
        }
        else
        {
            mgr.OriginContiguityNumber = 0;
        }
        for (int i = 0; i < sets.Count; i++)
        {
            ContiguousPartsSet<TPart> s = sets[i];
            ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)s).SetIsContiguous(s.ContiguityNumber == mgr.OriginContiguityNumber, mgr._partsManager);
        }
    }

    private static void ProcessPartsNeedingSetsCore<TPart>(CommonBaseContiguityManager<TPart> mgr) where TPart : CommonBasePart
    {
        List<TPart> needing = mgr._partsNeedingSets;
        CommonBasePartsManager<TPart> partsManager = mgr._partsManager;
        Dictionary<IntVector2, TPart>? simAdded = mgr._simulatedAddedParts;
        HashSet<TPart>? simRemoved = mgr._simulatedRemovedParts;
        Dictionary<TPart, ContiguousPartsSet<TPart>> setsByPart = mgr._setsByPart;
        List<ContiguousPartsSet<TPart>> contiguitySets = mgr._contiguitySets;
        for (int i = 0; i < needing.Count; i++)
        {
            TPart part = needing[i];
            using TempHashSet<ContiguousPartsSet<TPart>> adjacentSets = TempHashSet<ContiguousPartsSet<TPart>>.Alloc();
            AdjacencyFlags allowedContiguity = part.Rules.GetAllowedContiguity(part.Rotation, part.FlipX);
            IntRect physicalRect = part.PhysicalRect;
            foreach ((IntVector2 cell, AdjacencyFlags adjacency) in new AdjacentCellsEnumerator(physicalRect, allowedContiguity))
            {
                TPart? neighbor = partsManager[cell, PartRectType.Physical];
                if (neighbor != null && simRemoved != null && simRemoved.Contains(neighbor))
                {
                    neighbor = null;
                }
                if (neighbor != null || (simAdded != null && simAdded.TryGetValue(cell, out neighbor)))
                {
                    AdjacencyFlags neighborAllowed = neighbor.Rules.GetAllowedContiguity(Mathx.Wrap(neighbor.Rotation + 2, 4), neighbor.FlipX);
                    if ((adjacency & neighborAllowed) != AdjacencyFlags.None && setsByPart.TryGetValue(neighbor, out ContiguousPartsSet<TPart>? neighborSet))
                    {
                        adjacentSets.Add(neighborSet);
                    }
                }
            }
            ContiguousPartsSet<TPart>? chosen = null;
            foreach (ContiguousPartsSet<TPart> candidate in adjacentSets)
            {
                if ((candidate.Bounds.Width < 10 || (physicalRect.Left >= candidate.Bounds.Left && physicalRect.Right <= candidate.Bounds.Right))
                    && (candidate.Bounds.Height < 10 || (physicalRect.Top >= candidate.Bounds.Top && physicalRect.Bottom <= candidate.Bounds.Bottom))
                    && (chosen == null || candidate.Count < chosen.Count))
                {
                    chosen = candidate;
                }
            }
            if (chosen == null)
            {
                chosen = mgr.CreateSet(0, part);
                contiguitySets.Add(chosen);
            }
            else
            {
                ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)chosen).AddPart(part);
            }
            setsByPart.Add(part, chosen);
            foreach (ContiguousPartsSet<TPart> other in adjacentSets)
            {
                if (other != chosen)
                {
                    IntRect combined = IntRect.BoundRects(chosen.Bounds, other.Bounds);
                    if (combined.Width <= 10 && combined.Height <= 10)
                    {
                        CombineSetsCore(mgr, chosen, other);
                        continue;
                    }
                    ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)other).AddAdjacentSet(chosen);
                    ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)chosen).AddAdjacentSet(other);
                }
            }
        }
        needing.Clear();
    }

    private static void CombineSetsCore<TPart>(CommonBaseContiguityManager<TPart> mgr, ContiguousPartsSet<TPart> set1, ContiguousPartsSet<TPart> set2)
        where TPart : CommonBasePart
    {
        var set1Members = (CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)set1;
        List<TPart> parts = set2._parts;
        for (int i = 0; i < parts.Count; i++)
        {
            TPart part = parts[i];
            set1Members.AddPart(part);
            mgr._setsByPart[part] = set1;
        }
        ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)set2).ClearParts();
        foreach (ContiguousPartsSet<TPart> adjacentSet in set2._adjacent)
        {
            set1Members.AddAdjacentSet(adjacentSet);
            var adjMembers = (CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)adjacentSet;
            adjMembers.AddAdjacentSet(set1);
            adjMembers.RemoveAdjacentSet(set2);
        }
        mgr._contiguitySets.Remove(set2);
        set1Members.ResetIsContiguousToUnknown();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void OnPartRemoving(object instance, object args)
    {
        if (instance is CommonBaseContiguityManager<Part> parts) OnPartRemovingCore(parts, (PartRemovalArgs<Part>)args);
        else if (instance is CommonBaseContiguityManager<BlueprintPart> blueprints) OnPartRemovingCore(blueprints, (PartRemovalArgs<BlueprintPart>)args);
        else InvokeGeneric(nameof(OnPartRemovingCore), ContiguityPartType(instance), [instance, args]);
    }

    internal static void OnPartRemovingCore<TPart>(CommonBaseContiguityManager<TPart> mgr, PartRemovalArgs<TPart> args) where TPart : CommonBasePart
    {
        if (mgr._setsByPart.TryGetValue(args.Part, out ContiguousPartsSet<TPart>? set))
        {
            List<TPart> parts = set._parts;
            for (int i = 0; i < parts.Count; i++)
            {
                TPart item = parts[i];
                mgr._setsByPart.Remove(item);
                if (item != args.Part)
                {
                    mgr._partsNeedingSets.Add(item);
                }
            }
            foreach (ContiguousPartsSet<TPart> adjacentSet in set._adjacent)
            {
                ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)adjacentSet).RemoveAdjacentSet(set);
            }
            mgr._contiguitySets.Remove(set);
            ((CommonBaseContiguityManager<TPart>.IContiguousPartsSetMembers)set).ClearParts();
        }
        else
        {
            mgr._partsNeedingSets.Remove(args.Part);
        }
        mgr._checkContiguity = true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool WillRemainContiguousIfRemoved(object instance, object? part)
    {
        if (instance is CommonBaseContiguityManager<Part> parts) return WillRemainContiguousCore(parts, (Part?)part);
        if (instance is CommonBaseContiguityManager<BlueprintPart> blueprints) return WillRemainContiguousCore(blueprints, (BlueprintPart?)part);
        try
        {
            return (bool)typeof(ContiguityAlloc).GetMethod(nameof(WillRemainContiguousCore), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(ContiguityPartType(instance)).Invoke(null, [instance, part])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    internal static bool WillRemainContiguousCore<TPart>(CommonBaseContiguityManager<TPart> mgr, TPart? part) where TPart : CommonBasePart
    {
        if (part == null) throw new ArgumentNullException("part");
        if (TestNearby(mgr.Ship.Parts, part.PhysicalRect)) return true;
        mgr.SimulateRemovePart(part);
        UpdateContiguityCore(mgr);
        bool isContiguous = mgr.IsContiguous;
        mgr.UndoSimulateRemovePart(part);
        return isContiguous;
    }

    private sealed class RectDistanceComparer : IComparer<Part>
    {
        internal IntRect Target;

        public int Compare(Part? x, Part? y)
        {
            int a = x!.PhysicalRect.ManhattanDistanceTo(in Target);
            int b = y!.PhysicalRect.ManhattanDistanceTo(in Target);
            return a.CompareTo(b);
        }
    }

    private static RectDistanceComparer? _freeComparer;

    private static RectDistanceComparer RentComparer(IntRect target)
    {
        RectDistanceComparer comparer = Interlocked.Exchange(ref _freeComparer, null) ?? new RectDistanceComparer();
        comparer.Target = target;
        return comparer;
    }

    private static void ReturnComparer(RectDistanceComparer comparer) => Volatile.Write(ref _freeComparer, comparer);

    private static bool TestNearby(PartsManager shipParts, IntRect physicalRect)
    {
        IntRect wantedRect = physicalRect.Inflate(1);
        IntRect searchRect = physicalRect.Inflate(2);
        RectDistanceComparer comparer = RentComparer(wantedRect);
        try
        {
            using TempMinQueue<Part> queue = TempMinQueue<Part>.Alloc(comparer);
            using TempHashSet<Part> wanted = TempHashSet<Part>.Alloc();
            using TempHashSet<Part> visited = TempHashSet<Part>.Alloc();
            for (int y = wantedRect.Top; y < wantedRect.Bottom; y++)
            {
                for (int x = wantedRect.Left; x < wantedRect.Right; x++)
                {
                    var cell = new IntVector2(x, y);
                    if (physicalRect.Contains(in cell)) continue;
                    Part? neighbor = shipParts[cell, PartRectType.Physical];
                    if (neighbor == null) continue;
                    if (visited.Count == 0)
                    {
                        visited.Add(neighbor);
                        queue.Enqueue(neighbor);
                    }
                    else if (!visited.Contains(neighbor))
                    {
                        wanted.Add(neighbor);
                    }
                }
            }
            if (wanted.Count == 0) return true;
            while (queue.Count > 0)
            {
                Part current = queue.Dequeue();
                AdjacencyFlags allowedContiguity = current.Rules.GetAllowedContiguity(current.Rotation, current.FlipX);
                foreach ((IntVector2 cell, AdjacencyFlags adjacency) in new AdjacentCellsEnumerator(current.PhysicalRect, allowedContiguity))
                {
                    if (physicalRect.Contains(in cell) || !searchRect.Contains(in cell)) continue;
                    Part? next = shipParts[cell, PartRectType.Physical];
                    if (next == null) continue;
                    AdjacencyFlags nextAllowed = next.Rules.GetAllowedContiguity(Mathx.Wrap(next.Rotation + 2, 4), next.FlipX);
                    if ((adjacency & nextAllowed) != AdjacencyFlags.None && visited.Add(next))
                    {
                        if (wanted.Remove(next) && wanted.Count == 0) return true;
                        queue.Enqueue(next);
                    }
                }
            }
            return false;
        }
        finally
        {
            ReturnComparer(comparer);
        }
    }

    // ---- ConstructionManager.RefreshUnderlyingPartRemoves ------------------------------------------------------------

    public static void RefreshUnderlyingPartRemoves(ConstructionManager cm, IntRect affectedRegion)
    {
        PartsManager shipParts = cm.Ship.Parts;
        RectDistanceComparer comparer = RentComparer(affectedRegion);
        try
        {
            using TempMinQueue<Part> queue = TempMinQueue<Part>.Alloc(comparer);
            using TempHashSet<Part> wanted = TempHashSet<Part>.Alloc();
            using TempHashSet<Part> visited = TempHashSet<Part>.Alloc();
            IntRect inflated = affectedRegion.Inflate(1);
            for (int y = inflated.Top; y < inflated.Bottom; y++)
            {
                for (int x = inflated.Left; x < inflated.Right; x++)
                {
                    Part? part = shipParts[new IntVector2(x, y), PartRectType.Physical];
                    if (part == null) continue;
                    if (visited.Count == 0)
                    {
                        visited.Add(part);
                        queue.Enqueue(part);
                    }
                    else if (!visited.Contains(part))
                    {
                        wanted.Add(part);
                    }
                }
            }
            if (wanted.Count == 0) return;
            while (queue.Count > 0)
            {
                Part current = queue.Dequeue();
                if (cm._partRemoves.TryGetValue(current, out QueuedPartDeconstruction? remove) && remove.Part.Rules.IsUnderlying)
                {
                    cm.RefreshReady(remove);
                }
                if (cm._partAddsByCell.TryGetValue(current.Location, out List<QueuedPartConstruction>? adds))
                {
                    for (int i = 0; i < adds.Count; i++)
                    {
                        QueuedPartConstruction add = adds[i];
                        if (add.Part.Rules.TempConstructionPartPerTile != default)
                        {
                            cm.RefreshReady(add);
                        }
                    }
                }
                AdjacencyFlags allowedContiguity = current.Rules.GetAllowedContiguity(current.Rotation, current.FlipX);
                foreach ((IntVector2 cell, AdjacencyFlags adjacency) in new AdjacentCellsEnumerator(current.PhysicalRect, allowedContiguity))
                {
                    if (affectedRegion.Contains(in cell)) continue;
                    Part? next = shipParts[cell, PartRectType.Physical];
                    if (next == null) continue;
                    AdjacencyFlags nextAllowed = next.Rules.GetAllowedContiguity(Mathx.Wrap(next.Rotation + 2, 4), next.FlipX);
                    if ((adjacency & nextAllowed) != AdjacencyFlags.None && visited.Add(next))
                    {
                        if (wanted.Remove(next) && wanted.Count == 0) return;
                        queue.Enqueue(next);
                    }
                }
            }
        }
        finally
        {
            ReturnComparer(comparer);
        }
    }

    // ---- StructureContiguityManager.SplitIntoNewShips door collection ------------------------------------------------

    /// <summary>Appends every existing door bordering <paramref name="part"/> in exact <c>DoorsManager.GetAllDoorLocationsFor</c> order.</summary>
    public static void AddPartDoors(List<Door> dst, Part part)
    {
        IntRect rect = part.Rect;
        DoorsManager doors = part.Ship!.Doors;
        for (int x = rect.Left; x < rect.Right; x++)
        {
            Door? top = doors[new DoorLocation(new IntVector2(x, rect.Top), DoorOrientation.Horizontal)];
            if (top != null) dst.Add(top);
            Door? bottom = doors[new DoorLocation(new IntVector2(x, rect.Bottom), DoorOrientation.Horizontal)];
            if (bottom != null) dst.Add(bottom);
        }
        for (int y = rect.Top; y < rect.Bottom; y++)
        {
            Door? left = doors[new DoorLocation(new IntVector2(rect.Left, y), DoorOrientation.Vertical)];
            if (left != null) dst.Add(left);
            Door? right = doors[new DoorLocation(new IntVector2(rect.Right, y), DoorOrientation.Vertical)];
            if (right != null) dst.Add(right);
        }
    }

    // ---- Zero-alloc Circle.BoundPoints (exact FP parity with vanilla Welzl) ------------------------------------------

    /// <summary>
    /// Exact drop-in for <c>Circle.BoundPoints(IEnumerable&lt;Vector2&gt;, float)</c>: replaces <c>List.GetRange</c> copies
    /// and the <c>TrueForAll</c> closure with <c>(list, count)</c> slices while keeping every floating-point operation, cast,
    /// and NaN branch identical to vanilla.
    /// </summary>
    public static Circle? BoundPoints(IEnumerable<Vector2> points, float epsilon)
    {
        if (points == null) throw new ArgumentNullException("points");
        using TempList<Vector2> list = TempList<Vector2>.Alloc();
        list.AddRange(points);
        using (TempFastRand rand = TempFastRand.Alloc(0uL))
        {
            rand.RandomizeOrder(list);
        }
        Circle? result = null;
        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            Vector2 p = list[i];
            if (!result.HasValue || !ContainsEpsilon(result.Value, p, epsilon))
            {
                result = MakeCircleOnePoint(list, i + 1, p, epsilon);
            }
        }
        return result;
    }

    private static bool ContainsEpsilon(Circle c, Vector2 point, float epsilon) =>
        c.Center.DistanceSquaredTo(in point) <= (c.Radius + epsilon).Squared();

    private static Circle MakeCircleOnePoint(List<Vector2> points, int count, Vector2 p, float epsilon)
    {
        var circle = new Circle(in p, 0f);
        for (int j = 0; j < count; j++)
        {
            Vector2 q = points[j];
            if (!ContainsEpsilon(circle, q, epsilon))
            {
                circle = !circle.Radius.Equals(0f)
                    ? MakeCircleTwoPoints(points, j + 1, p, q, epsilon)
                    : MakeDiameter(p, q);
            }
        }
        return circle;
    }

    private static Circle MakeCircleTwoPoints(List<Vector2> points, int count, Vector2 p, Vector2 q, float epsilon)
    {
        Circle temp = MakeDiameter(p, q);
        bool allIn = true;
        for (int i = 0; i < count; i++)
        {
            if (!ContainsEpsilon(temp, points[i], epsilon))
            {
                allIn = false;
                break;
            }
        }
        if (allIn) return temp;

        Circle? left = null;
        Circle? right = null;
        for (int i = 0; i < count; i++)
        {
            Vector2 v = points[i];
            Vector2 pq = q - p;
            double cross = pq.Cross(v - p);
            Circle? c = MakeCircumcircle(p, q, v);
            if (!c.HasValue) continue;
            if (cross > 0.0)
            {
                if (!left.HasValue || pq.Cross(c.Value.Center - p) > pq.Cross(left.Value.Center - p))
                {
                    left = c;
                }
            }
            else if (cross < 0.0)
            {
                if (!right.HasValue || pq.Cross(c.Value.Center - p) < pq.Cross(right.Value.Center - p))
                {
                    right = c;
                }
            }
        }
        if (!left.HasValue) return right.GetValueOrDefault(temp);
        if (!right.HasValue) return left.Value;
        return left.Value.Radius <= right.Value.Radius ? left.Value : right.Value;
    }

    private static Circle? MakeCircumcircle(Vector2 a, Vector2 b, Vector2 c)
    {
        float denom = (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y)) * 2f;
        if (denom.Equals(0f)) return null;
        float x = (a.LengthSquared * (b.Y - c.Y) + b.LengthSquared * (c.Y - a.Y) + c.LengthSquared * (a.Y - b.Y)) / denom;
        float y = (a.LengthSquared * (c.X - b.X) + b.LengthSquared * (a.X - c.X) + c.LengthSquared * (b.X - a.X)) / denom;
        var center = new Vector2(x, y);
        return new Circle(in center, center.DistanceTo(in a));
    }

    private static Circle MakeDiameter(Vector2 a, Vector2 b) =>
        new(new Vector2((a.X + b.X) / 2f, (a.Y + b.Y) / 2f), a.DistanceTo(in b) / 2f);
}
