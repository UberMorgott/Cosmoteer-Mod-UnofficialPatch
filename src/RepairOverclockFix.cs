using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Ships.Construction;
using Cosmoteer.Ships.Parts.Logic;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Vanilla <see cref="ShipConstructionToggle"/> (<c>OverclockConstructionOverride</c>, <c>IgnoreRepairs = true</c>)
/// checks <see cref="ConstructionManager.HasAnyNonRepairsQueued"/>, which treats every queued part/door construction as
/// a non-repair even when <see cref="QueuedPartConstruction.IsRepair"/> / <see cref="QueuedDoorConstruction.IsRepair"/>
/// is <c>true</c>. Clicking Repair All on a ship with destroyed parts or doors therefore trips the override and wipes
/// active overclocks.
/// <para/>
/// Patches only <see cref="ShipConstructionToggle.OnConstructionChanged"/> to redirect that single call to
/// <see cref="HasAnyNonRepairsQueuedForToggle"/>. <see cref="ConstructionManager.HasAnyNonRepairsQueued"/> itself stays
/// vanilla so <c>Ship.SaveDesignToTextureData</c> keeps its physical-vs-blueprint screenshot behavior unchanged.
/// Off: <c>UNOFFICIAL_PATCH_REPAIR_OVERCLOCK_FIX=0</c>.
/// </summary>
internal static class RepairOverclockFix
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_REPAIR_OVERCLOCK_FIX"));
    internal static bool IsRequested(string? value) => value != "0";

    private const string OnConstructionChangedIlSha256 = "7F8989C9E4DAE4A70408D072068C845E636DF74BC822CF8FA2F156C2B4B64D70";
    private const string HasAnyNonRepairsQueuedIlSha256 = "654E12AEA4254B063976C059264149C29833C22E12224F54FE58F79505EEA2AB";

    internal static readonly MethodInfo Target = AccessTools.Method(typeof(ShipConstructionToggle), "OnConstructionChanged", [typeof(object), typeof(EventArgs)])
        ?? throw new MissingMethodException(nameof(ShipConstructionToggle), "OnConstructionChanged");

    internal static readonly MethodInfo HasAnyNonRepairsQueuedGetter = AccessTools.PropertyGetter(typeof(ConstructionManager), nameof(ConstructionManager.HasAnyNonRepairsQueued))
        ?? throw new MissingMethodException(nameof(ConstructionManager), "get_HasAnyNonRepairsQueued");

    private static readonly MethodInfo ToggleHelper = AccessTools.Method(typeof(RepairOverclockFix), nameof(HasAnyNonRepairsQueuedForToggle), [typeof(ConstructionManager)])
        ?? throw new MissingMethodException(nameof(RepairOverclockFix), nameof(HasAnyNonRepairsQueuedForToggle));

    private static readonly AccessTools.FieldRef<List<QueuedPartConstruction>, int> PartAddsVersion =
        AccessTools.FieldRefAccess<List<QueuedPartConstruction>, int>("_version");

    private static readonly AccessTools.FieldRef<List<QueuedDoorConstruction>, int> DoorAddsVersion =
        AccessTools.FieldRefAccess<List<QueuedDoorConstruction>, int>("_version");

    private static readonly ConditionalWeakTable<ConstructionManager, AddScanCache> ScanCache = new();
    private static long _scanCount;

    internal static long ScanCount => Volatile.Read(ref _scanCount);

    private sealed class AddScanCache
    {
        internal bool Initialized;
        internal List<QueuedPartConstruction>? PartAdds;
        internal int PartVersion;
        internal int PartCount;
        internal List<QueuedDoorConstruction>? DoorAdds;
        internal int DoorVersion;
        internal int DoorCount;
        internal bool AnyNonRepairAdd;
    }

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? [(Target, typeof(RepairOverclockFix))] : [];

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        _ = Patcher.RequireIl(
            PatchProcessor.GetOriginalInstructions(HasAnyNonRepairsQueuedGetter),
            HasAnyNonRepairsQueuedIlSha256,
            "ConstructionManager.get_HasAnyNonRepairsQueued");
        List<CodeInstruction> code = Patcher.RequireIl(instructions, OnConstructionChangedIlSha256, "ShipConstructionToggle.OnConstructionChanged");

        int sites = 0;
        foreach (CodeInstruction ci in code)
        {
            if (ci.opcode != OpCodes.Callvirt || !Equals(ci.operand, HasAnyNonRepairsQueuedGetter))
            {
                continue;
            }

            ci.opcode = OpCodes.Call;
            ci.operand = ToggleHelper;
            sites++;
        }

        if (sites != 1)
        {
            throw new InvalidOperationException($"ShipConstructionToggle.OnConstructionChanged: {sites} HasAnyNonRepairsQueued call sites, expected 1");
        }

        return code;
    }

    /// <summary>
    /// Returns <c>true</c> if any part/door removal is queued, or any queued part/door addition has <c>!IsRepair</c>.
    /// Pure repair-only queues (all additions marked <c>IsRepair</c>, zero removals) return <c>false</c>.
    /// Caches the addition-list scan per <see cref="ConstructionManager"/> keyed by exact <c>List&lt;T&gt;._version</c>
    /// and count so bulk Repair All across many toggles scans once per queue mutation.
    /// </summary>
    public static bool HasAnyNonRepairsQueuedForToggle(ConstructionManager cm)
    {
        if (cm._orderedPartRemoves.Count > 0 || cm._orderedDoorRemoves.Count > 0)
        {
            return true;
        }

        List<QueuedPartConstruction> partAdds = cm._orderedPartAdds;
        List<QueuedDoorConstruction> doorAdds = cm._orderedDoorAdds;
        int partCount = partAdds.Count;
        int doorCount = doorAdds.Count;
        if (partCount == 0 && doorCount == 0)
        {
            return false;
        }

        int partVersion = PartAddsVersion(partAdds);
        int doorVersion = DoorAddsVersion(doorAdds);
        AddScanCache entry = ScanCache.GetOrCreateValue(cm);
        if (entry.Initialized
            && ReferenceEquals(entry.PartAdds, partAdds)
            && entry.PartVersion == partVersion
            && entry.PartCount == partCount
            && ReferenceEquals(entry.DoorAdds, doorAdds)
            && entry.DoorVersion == doorVersion
            && entry.DoorCount == doorCount)
        {
            return entry.AnyNonRepairAdd;
        }

        Interlocked.Increment(ref _scanCount);
        bool anyNonRepair = false;
        for (int i = 0; i < partCount; i++)
        {
            if (!partAdds[i].IsRepair)
            {
                anyNonRepair = true;
                break;
            }
        }

        if (!anyNonRepair)
        {
            for (int i = 0; i < doorCount; i++)
            {
                if (!doorAdds[i].IsRepair)
                {
                    anyNonRepair = true;
                    break;
                }
            }
        }

        entry.PartAdds = partAdds;
        entry.PartVersion = partVersion;
        entry.PartCount = partCount;
        entry.DoorAdds = doorAdds;
        entry.DoorVersion = doorVersion;
        entry.DoorCount = doorCount;
        entry.AnyNonRepairAdd = anyNonRepair;
        entry.Initialized = true;
        return anyNonRepair;
    }
}
