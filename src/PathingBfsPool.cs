using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Ships.Crew.Pathing;
using Cosmoteer.Ships.Parts;
using Halfling.Geometry;
using Halfling.Performance;
using Halfling.Pooling;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates per-search <c>HashSet&lt;IntVector2&gt;</c>, dual <c>Queue&lt;IntVector2&gt;</c>,
/// <c>IntRect.GetEnumerator</c>, and per-cell <c>GetAdjacentPassableCells</c> iterator allocations in
/// <c>PathManager.BreadthFirstPassabilitySearch</c> by renting pooled <see cref="TempHashSet{T}"/> and
/// <see cref="TempQueue{T}"/> instances with guaranteed <c>try</c>/<c>finally</c> return on completion, early
/// <c>break</c>, or exception. Preserves exact vanilla seed order, depth bounds, yield-before-expansion timing,
/// neighbor evaluation order, and <c>allowCell</c> call trace.
/// Off: <c>UNOFFICIAL_PATCH_PATHING_BFS_POOL=0</c>.
/// </summary>
internal static class PathingBfsPool
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_PATHING_BFS_POOL"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string BfsIlSha256 = "5585A6A9C9F062475C743B4CED93BD59B342B856DBA8306C9C8789ECC721E935";
    private const string BfsMoveNextIlSha256 = "E058E0BAC37417C8C12F9897326E6AD74A2153726692F96901407C3A93749C18";
    private const string AdjacentIlSha256 = "C1D7D22DEE39AA892C82DD8F1325DEA16C43B527BE3B25EED22B6AAFFAB33CE3";
    private const string AdjacentMoveNextIlSha256 = "92B6DAF79741525DFB9FC3BCBD0E56DDBE8B862CD1D08B7BCF0E4A2365C0C02A";
    private const string IntRectGetEnumeratorIlSha256 = "4471978AF5B97FAA8F3071E7C531658104C2F649D3DCFC3F90A2B18D5305F8F2";
    private const string IntRectMoveNextIlSha256 = "178D80694767B51775F42B6F754256298E4875AE1B5F7FC6954F8104A635DD16";

    internal static readonly MethodInfo Target = AccessTools.Method(
        typeof(PathManager),
        nameof(PathManager.BreadthFirstPassabilitySearch),
        [typeof(IntRect), typeof(int), typeof(Predicate<IntVector2>), typeof(PartRules)])
        ?? throw new MissingMethodException(nameof(PathManager), nameof(PathManager.BreadthFirstPassabilitySearch));

    internal static readonly MethodInfo BfsMoveNextMethod = ResolveIteratorMoveNext(Target);

    internal static readonly MethodInfo GetAdjacentMethod = AccessTools.Method(
        typeof(PathManager),
        "GetAdjacentPassableCells",
        [typeof(IntVector2), typeof(PartRules)])
        ?? throw new MissingMethodException(nameof(PathManager), "GetAdjacentPassableCells");

    internal static readonly MethodInfo AdjacentMoveNextMethod = ResolveIteratorMoveNext(GetAdjacentMethod);

    internal static readonly MethodInfo IntRectGetEnumeratorMethod = AccessTools.Method(
        typeof(IntRect),
        nameof(IntRect.GetEnumerator),
        Type.EmptyTypes)
        ?? throw new MissingMethodException(nameof(IntRect), nameof(IntRect.GetEnumerator));

    internal static readonly MethodInfo IntRectMoveNextMethod = ResolveIteratorMoveNext(IntRectGetEnumeratorMethod);

    internal static readonly MethodBase[] Dependencies =
    [
        BfsMoveNextMethod,
        GetAdjacentMethod,
        AdjacentMoveNextMethod,
        IntRectGetEnumeratorMethod,
        IntRectMoveNextMethod,
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? [(Target, typeof(PathingBfsPool))]
        : [];

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        _ = Patcher.RequireIl(instructions, BfsIlSha256, "PathManager.BreadthFirstPassabilitySearch");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(BfsMoveNextMethod), BfsMoveNextIlSha256, "PathManager.<BreadthFirstPassabilitySearch>.MoveNext");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(GetAdjacentMethod), AdjacentIlSha256, "PathManager.GetAdjacentPassableCells");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(AdjacentMoveNextMethod), AdjacentMoveNextIlSha256, "PathManager.<GetAdjacentPassableCells>.MoveNext");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(IntRectGetEnumeratorMethod), IntRectGetEnumeratorIlSha256, "IntRect.GetEnumerator");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(IntRectMoveNextMethod), IntRectMoveNextIlSha256, "IntRect.<GetEnumerator>.MoveNext");
        return
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldarg_1),
            new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_3),
            new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PathingBfsPool), nameof(BreadthFirstPassabilitySearch))),
            new CodeInstruction(OpCodes.Ret),
        ];
    }

    private static MethodInfo ResolveIteratorMoveNext(MethodInfo iteratorMethod)
    {
        Type stateMachine = iteratorMethod.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType
            ?? throw new MissingMemberException(iteratorMethod.DeclaringType?.Name, iteratorMethod.Name + " state machine");
        return stateMachine.GetMethod("MoveNext", DeclaredAll)
            ?? throw new MissingMethodException(stateMachine.Name, "MoveNext");
    }

    public static IEnumerable<(IntVector2 Cell, int Distance)> BreadthFirstPassabilitySearch(
        PathManager pathManager,
        IntRect searchOrigin,
        int maxBreadthExpansions,
        Predicate<IntVector2>? allowCell,
        PartRules? overrideOriginType)
    {
        TempHashSet<IntVector2>? foundCells = null;
        TempQueue<IntVector2>? cellsToProcess = null;
        TempQueue<IntVector2>? newCellsToProcess = null;
        try
        {
            foundCells = TempHashSet<IntVector2>.Alloc();
            cellsToProcess = TempQueue<IntVector2>.Alloc();
            newCellsToProcess = TempQueue<IntVector2>.Alloc();

            for (int y = searchOrigin.Top; y < searchOrigin.Bottom; y++)
            {
                for (int x = searchOrigin.Left; x < searchOrigin.Right; x++)
                {
                    var item = new IntVector2(x, y);
                    cellsToProcess.Enqueue(item);
                    foundCells.Add(item);
                }
            }

            for (int i = 0; i <= maxBreadthExpansions; i++)
            {
                if (cellsToProcess.Count <= 0)
                {
                    break;
                }
                while (cellsToProcess.Count > 0)
                {
                    IntVector2 cell = cellsToProcess.Dequeue();
                    yield return (Cell: cell, Distance: i);

                    PartRules? overrideCellType = searchOrigin.Contains(in cell) ? overrideOriginType : null;
                    if (overrideCellType != null)
                    {
                        var left = new IntVector2(cell.X - 1, cell.Y);
                        var right = new IntVector2(cell.X + 1, cell.Y);
                        var up = new IntVector2(cell.X, cell.Y - 1);
                        var down = new IntVector2(cell.X, cell.Y + 1);
                        PartsManager parts = pathManager.Ship.Parts;
                        Part? leftPart = parts[left, PartRectType.Physical];
                        Part? rightPart = parts[right, PartRectType.Physical];
                        Part? upPart = parts[up, PartRectType.Physical];
                        Part? downPart = parts[down, PartRectType.Physical];
                        if (leftPart != null && !leftPart.IsWalledAgainst(overrideCellType, cell))
                        {
                            TryEnqueueNeighbor(left, foundCells, newCellsToProcess, allowCell);
                        }
                        if (rightPart != null && !rightPart.IsWalledAgainst(overrideCellType, cell))
                        {
                            TryEnqueueNeighbor(right, foundCells, newCellsToProcess, allowCell);
                        }
                        if (upPart != null && !upPart.IsWalledAgainst(overrideCellType, cell))
                        {
                            TryEnqueueNeighbor(up, foundCells, newCellsToProcess, allowCell);
                        }
                        if (downPart != null && !downPart.IsWalledAgainst(overrideCellType, cell))
                        {
                            TryEnqueueNeighbor(down, foundCells, newCellsToProcess, allowCell);
                        }
                    }
                    else
                    {
                        int y = cell.X - pathManager._bounds.X;
                        int z = cell.Y - pathManager._bounds.Y;
                        Fast3DArray<float> baseCosts = pathManager._baseCosts!;
                        float upCost = baseCosts[0, y, z];
                        float leftCost = baseCosts[1, y, z];
                        float rightCost = baseCosts[2, y, z];
                        float downCost = baseCosts[3, y, z];
                        if (!float.IsPositiveInfinity(upCost))
                        {
                            TryEnqueueNeighbor(new IntVector2(cell.X, cell.Y - 1), foundCells, newCellsToProcess, allowCell);
                        }
                        if (!float.IsPositiveInfinity(leftCost))
                        {
                            TryEnqueueNeighbor(new IntVector2(cell.X - 1, cell.Y), foundCells, newCellsToProcess, allowCell);
                        }
                        if (!float.IsPositiveInfinity(rightCost))
                        {
                            TryEnqueueNeighbor(new IntVector2(cell.X + 1, cell.Y), foundCells, newCellsToProcess, allowCell);
                        }
                        if (!float.IsPositiveInfinity(downCost))
                        {
                            TryEnqueueNeighbor(new IntVector2(cell.X, cell.Y + 1), foundCells, newCellsToProcess, allowCell);
                        }
                    }
                }
                (cellsToProcess, newCellsToProcess) = (newCellsToProcess, cellsToProcess);
            }
        }
        finally
        {
            newCellsToProcess?.Dispose();
            cellsToProcess?.Dispose();
            foundCells?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void TryEnqueueNeighbor(
        IntVector2 cell,
        TempHashSet<IntVector2> foundCells,
        TempQueue<IntVector2> newCellsToProcess,
        Predicate<IntVector2>? allowCell)
    {
        if (!foundCells.Contains(cell) && (allowCell == null || allowCell(cell)))
        {
            foundCells.Add(cell);
            newCellsToProcess.Enqueue(cell);
        }
    }
}
