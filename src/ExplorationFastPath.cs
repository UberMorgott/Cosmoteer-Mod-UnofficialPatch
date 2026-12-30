using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Modes.Career;
using Cosmoteer.Simulation;
using Halfling.Geometry;
using Halfling.Graphics;
using Halfling.Performance;
using Halfling.Scene2D;
using Halfling.Serialization.Generic;
using Halfling.Timing;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Tracks the exact count of unexplored (<c>false</c>) cells in <see cref="ExplorationManager._exploredSectors"/> per
/// manager instance via a <see cref="ConditionalWeakTable{TKey, TValue}"/>. Once every cell is <c>true</c>
/// (<c>UnexploredCount == 0</c>):
/// <list type="bullet">
/// <item><c>ExplorationManager.IsUnexplored&lt;RotRect&gt;</c> returns <c>false</c> in O(1) instead of scanning all
/// grid cells twice per frame (main viewport + minimap).</item>
/// <item><c>ExplorationManager.UpdateExploredSectors</c> still refreshes deterministic team-0 radar circles via
/// <c>SimShipsManager.GetRadarCirclesForTeam(0, deterministic: true)</c> and skips the O(C * R^2) sector loops,
/// leaving breadcrumbs (<c>UpdateBreadcrumbTrails</c>), texture lerp tasks, and <c>GetIntegrityHash</c> untouched.</item>
/// </list>
/// <c>IsExplored&lt;TShape&gt;</c> is never patched (outside-grid shapes must keep returning <c>false</c>),
/// <c>DisableExploration</c> never fakes <c>UnexploredCount == 0</c>, and untracked or replaced grids fall back to
/// vanilla immediately. Off: <c>UNOFFICIAL_PATCH_EXPLORATION_FAST_PATH=0</c>.
/// </summary>
internal static class ExplorationFastPath
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_EXPLORATION_FAST_PATH"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags DeclaredAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string CtorIlSha256 = "AE530952A539CB4E6B3A221A92CA6DFA672EE786261740DDB7F7DD9D023D3D90";
    private const string ReadContentIlSha256 = "020D4825F6B239C57375FA75DB6773E8E0FB0B6E102B365BCB9F937ACEBBD05E";
    private const string UpdateExploredSectorsIlSha256 = "0A1D3B298D10D8FA6CD85E364E5AC325BD6FFC5F23399EB6FDB73EBF06FC4379";
    private const string IsUnexploredIlSha256 = "EEAC57FDA496B7B02F87778D82AE96BB2AF05276006507A0AFFEDBAD3B0B0269";
    private const string FixedUpdateIlSha256 = "700D132A84CE966F008D72EBD0DB8A58239AFF651FED600F33EA9A460E72B5B1";
    private const string DrawUnexploredIlSha256 = "B7357AD717C5AD2CF65A94F7AC3F1E2370C2D210B29D1B320711246B8BE6E666";
    private const string GetIntegrityHashIlSha256 = "7BF19BA6F375E1C927C9C95E31F75334E8B244422C00C6D00A4CD003E4748820";
    private const string GetRadarCirclesIlSha256 = "F2729B17EEA1401BC851EF35A4F2BBCC207F9AADD3D75E9D6E9F059B054E0827";

    internal static readonly ConstructorInfo CtorTarget =
        typeof(ExplorationManager).GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [typeof(SimRoot)], null)
        ?? throw new MissingMethodException(nameof(ExplorationManager), ".ctor(SimRoot)");

    internal static readonly MethodInfo ReadContentTarget = FindReadContentFrom();

    internal static readonly MethodInfo UpdateExploredSectorsTarget =
        AccessTools.Method(typeof(ExplorationManager), "UpdateExploredSectors", Type.EmptyTypes)
        ?? throw new MissingMethodException(nameof(ExplorationManager), "UpdateExploredSectors");

    private static readonly MethodInfo IsUnexploredOpenMethod =
        typeof(ExplorationManager).GetMethod(nameof(ExplorationManager.IsUnexplored), BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
        ?? throw new MissingMethodException(nameof(ExplorationManager), nameof(ExplorationManager.IsUnexplored));

    internal static readonly MethodInfo IsUnexploredTarget = IsUnexploredOpenMethod.MakeGenericMethod(typeof(RotRect));

    private static readonly MethodInfo FixedUpdateMethod =
        AccessTools.Method(typeof(ExplorationManager), "FixedUpdate", [typeof(FixedUpdater), typeof(SceneRoot)])
        ?? throw new MissingMethodException(nameof(ExplorationManager), "FixedUpdate");

    private static readonly MethodInfo DrawUnexploredMethod =
        AccessTools.Method(typeof(ExplorationManager), "DrawUnexplored", [typeof(Color), typeof(RotRect)])
        ?? throw new MissingMethodException(nameof(ExplorationManager), "DrawUnexplored");

    private static readonly MethodInfo GetIntegrityHashMethod =
        AccessTools.Method(typeof(ExplorationManager), nameof(ExplorationManager.GetIntegrityHash), [typeof(IntegrityHash)])
        ?? throw new MissingMethodException(nameof(ExplorationManager), nameof(ExplorationManager.GetIntegrityHash));

    private static readonly MethodInfo GetRadarCirclesMethod =
        AccessTools.Method(typeof(SimShipsManager), nameof(SimShipsManager.GetRadarCirclesForTeam), [typeof(int), typeof(bool)])
        ?? throw new MissingMethodException(nameof(SimShipsManager), nameof(SimShipsManager.GetRadarCirclesForTeam));

    private static readonly FieldInfo ExploredSectorsField =
        typeof(ExplorationManager).GetField("_exploredSectors", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingFieldException(nameof(ExplorationManager), "_exploredSectors");

    private static readonly MethodInfo Fast2DGetItemMethod =
        typeof(Fast2DArray<bool>).GetMethod("get_Item", BindingFlags.Instance | BindingFlags.Public, null, [typeof(int), typeof(int)], null)
        ?? throw new MissingMethodException(nameof(Fast2DArray<bool>), "get_Item(int, int)");

    internal static readonly (MethodBase Target, Type Patch)[] Targets =
    [
        (CtorTarget, typeof(CtorHook)),
        (ReadContentTarget, typeof(ReadContentHook)),
        (UpdateExploredSectorsTarget, typeof(UpdateExploredSectorsHook)),
        (IsUnexploredTarget, typeof(IsUnexploredHook)),
    ];

    internal static readonly MethodBase[] Dependencies =
    [
        CtorTarget,
        ReadContentTarget,
        UpdateExploredSectorsTarget,
        IsUnexploredTarget,
        FixedUpdateMethod,
        DrawUnexploredMethod,
        GetIntegrityHashMethod,
        GetRadarCirclesMethod,
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? Targets : [];

    internal sealed class State
    {
        public Fast2DArray<bool>? Grid;
        public int UnexploredCount;
    }

    private static readonly ConditionalWeakTable<ExplorationManager, State> States = new();
    private static int _ready;
    private static string? _foreign, _loggedForeign;
    private static HashSet<(Module, int)>? _dependencySet;

    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null;

    private static MethodInfo FindReadContentFrom()
    {
        InterfaceMapping map = typeof(ExplorationManager).GetInterfaceMap(typeof(IGenericContentDeserializable));
        for (int i = 0; i < map.InterfaceMethods.Length; i++)
            if (map.InterfaceMethods[i].Name == nameof(IGenericContentDeserializable.ReadContentFrom))
                return map.TargetMethods[i];
        throw new MissingMethodException(nameof(ExplorationManager), nameof(IGenericContentDeserializable.ReadContentFrom));
    }

    internal static void ValidateNative()
    {
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(CtorTarget), CtorIlSha256, "ExplorationManager..ctor");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(ReadContentTarget), ReadContentIlSha256, "ExplorationManager.ReadContentFrom");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(UpdateExploredSectorsTarget), UpdateExploredSectorsIlSha256, "ExplorationManager.UpdateExploredSectors");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(IsUnexploredTarget), IsUnexploredIlSha256, "ExplorationManager.IsUnexplored<RotRect>");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(FixedUpdateMethod), FixedUpdateIlSha256, "ExplorationManager.FixedUpdate");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(DrawUnexploredMethod), DrawUnexploredIlSha256, "ExplorationManager.DrawUnexplored");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(GetIntegrityHashMethod), GetIntegrityHashIlSha256, "ExplorationManager.GetIntegrityHash");
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(GetRadarCirclesMethod), GetRadarCirclesIlSha256, "SimShipsManager.GetRadarCirclesForTeam");
        RequireAuditedGridAccesses();
    }

    /// <summary>Ensures no unaudited method in ExplorationManager reads or writes <c>_exploredSectors</c>.</summary>
    internal static void RequireAuditedGridAccesses()
    {
        foreach (MethodBase rawMethod in DeclaredMethods(typeof(ExplorationManager)))
        {
            MethodBase method = rawMethod;
            if (method.ContainsGenericParameters)
            {
                if (method is MethodInfo gm && gm.IsGenericMethodDefinition
                    && gm.DeclaringType == typeof(ExplorationManager)
                    && gm.Name is nameof(ExplorationManager.IsExplored) or nameof(ExplorationManager.IsUnexplored)
                    && gm.GetGenericArguments().Length == 1)
                {
                    method = gm.MakeGenericMethod(typeof(RotRect));
                }
                else
                {
                    throw new NotSupportedException("Unaudited generic method in ExplorationManager: " + method.DeclaringType?.Name + "." + method.Name);
                }
            }
            bool touchesGrid = false;
            bool writesGrid = false;
            foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(method))
            {
                if (ci.operand is FieldInfo f && SameField(f, ExploredSectorsField))
                {
                    touchesGrid = true;
                    if (ci.opcode == OpCodes.Stfld || ci.opcode == OpCodes.Ldflda) writesGrid = true;
                }
                else if (ci.opcode == OpCodes.Stind_I1)
                {
                    writesGrid = true;
                }
                else if (ci.operand is MethodInfo m && m.DeclaringType == typeof(Fast2DArray<bool>)
                    && m.Name is not ("get_Item" or "get_Width" or "get_Height"))
                {
                    writesGrid = true;
                }
            }
            if (!touchesGrid) continue;
            bool auditedWriter = SameMethod(method, CtorTarget)
                || SameMethod(method, ReadContentTarget)
                || SameMethod(method, UpdateExploredSectorsTarget);
            if (auditedWriter) continue;
            bool auditedReader = method.DeclaringType == typeof(ExplorationManager)
                && method.Name is nameof(ExplorationManager.GetIntegrityHash)
                    or nameof(ExplorationManager.IsExplored)
                    or nameof(ExplorationManager.IsUnexplored)
                    or "DrawUnexplored";
            if (!auditedReader || writesGrid)
                throw new NotSupportedException("Unaudited _exploredSectors access in " + method.DeclaringType?.Name + "." + method.Name);
        }
    }

    private static bool SameField(FieldInfo a, FieldInfo b) => a.Module == b.Module && a.MetadataToken == b.MetadataToken;
    private static bool SameMethod(MethodBase a, MethodBase b) => a.Module == b.Module && a.MetadataToken == b.MetadataToken;

    private static IEnumerable<MethodBase> DeclaredMethods(Type type)
    {
        foreach (MethodBase method in type.GetMethods(DeclaredAll).Cast<MethodBase>().Concat(type.GetConstructors(DeclaredAll)))
            if (method.GetMethodBody() != null) yield return method;
        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            foreach (MethodBase method in DeclaredMethods(nested))
                yield return method;
    }

    /// <summary>Throws when the game changed or any hook is missing (rolls back every patch).</summary>
    internal static bool Initialize() => !Requested || InitializeInstalled();

    internal static bool InitializeInstalled()
    {
        ValidateNative();
        foreach ((MethodBase target, Type patch) in Targets)
        {
            Patches? patches = Harmony.GetPatchInfo(target);
            bool hasTranspiler = patches != null && patches.Transpilers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch);
            bool hasPostfix = patch.GetMethod("Postfix", BindingFlags.Public | BindingFlags.Static) == null
                || (patches != null && patches.Postfixes.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch));
            bool hasFinalizer = patch.GetMethod("Finalizer", BindingFlags.Public | BindingFlags.Static) == null
                || (patches != null && patches.Finalizers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == patch));
            if (!hasTranspiler || !hasPostfix || !hasFinalizer)
                throw new InvalidOperationException("ExplorationFastPath hook missing on " + target.DeclaringType?.Name + "." + target.Name);
            if (!Patcher.TryDisableInlining(target, out string? error))
                throw new NotSupportedException(error);
        }
        _dependencySet = Dependencies.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("Exploration fast path ready");
        return true;
    }

    internal static bool IsDependency(MethodBase method) =>
        _dependencySet != null && _dependencySet.Contains((method.Module, method.MetadataToken));

    internal static void SetForeign(string? reason)
    {
        string? previous = Interlocked.Exchange(ref _foreign, reason);
        if (!string.Equals(previous, reason, StringComparison.Ordinal))
        {
            States.Clear();
            if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
                Log.Info("Exploration fast path paused (vanilla exploration): " + reason);
        }
    }

    private static string? ScanForeign()
    {
        foreach (MethodBase method in Dependencies)
        {
            Patches? patches = Harmony.GetPatchInfo(method);
            if (patches == null) continue;
            foreach (string owner in patches.Owners)
                if (owner != Patcher.HarmonyId) return "foreign Harmony owner " + owner + " on " + method.DeclaringType?.Name + "." + method.Name;
        }
        return null;
    }

    internal static void Disable()
    {
        Volatile.Write(ref _ready, 0);
        States.Clear();
    }

    internal static int CountUnexplored(bool[] cells)
    {
        int count = 0;
        for (int i = 0; i < cells.Length; i++)
            if (!cells[i]) count++;
        return count;
    }

    internal static void Recount(ExplorationManager manager)
    {
        if ((object?)manager._exploredSectors is not Fast2DArray<bool> { InternalArray: { } cells } grid)
        {
            States.Remove(manager);
            return;
        }
        int count = CountUnexplored(cells);
        State state = States.GetOrCreateValue(manager);
        state.Grid = grid;
        state.UnexploredCount = count;
    }

    internal static void Invalidate(ExplorationManager manager) => States.Remove(manager);

    internal static void OnCellExplored(ExplorationManager manager)
    {
        if (!States.TryGetValue(manager, out State? state)) return;
        if (!ReferenceEquals(state.Grid, manager._exploredSectors) || state.UnexploredCount <= 0)
        {
            States.Remove(manager);
            return;
        }
        state.UnexploredCount--;
    }

    internal static bool IsAllExplored(ExplorationManager manager) =>
        Active
        && States.TryGetValue(manager, out State? state)
        && state.Grid != null
        && ReferenceEquals(state.Grid, manager._exploredSectors)
        && state.UnexploredCount == 0;

    internal static bool TrySkipUpdateExploredSectors(ExplorationManager manager)
    {
        if (!IsAllExplored(manager)) return false;
        _ = manager.Sim.Ships.GetRadarCirclesForTeam(0, deterministic: true);
        return true;
    }

    internal static bool TryGetTrackedUnexploredCount(ExplorationManager manager, out int count)
    {
        if (States.TryGetValue(manager, out State? state) && state.Grid != null && ReferenceEquals(state.Grid, manager._exploredSectors))
        {
            count = state.UnexploredCount;
            return true;
        }
        count = -1;
        return false;
    }

    public static class CtorHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            ValidateNative();
            return Patcher.RequireIl(instructions, CtorIlSha256, "ExplorationManager..ctor");
        }

        public static void Postfix(ExplorationManager __instance) => Recount(__instance);
    }

    public static class ReadContentHook
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            ValidateNative();
            return Patcher.RequireIl(instructions, ReadContentIlSha256, "ExplorationManager.ReadContentFrom");
        }

        public static void Finalizer(ExplorationManager __instance, Exception? __exception)
        {
            if (__exception == null) Recount(__instance);
            else Invalidate(__instance);
        }
    }

    public static class UpdateExploredSectorsHook
    {
        private static readonly MethodInfo TrySkipMethod =
            AccessTools.Method(typeof(ExplorationFastPath), nameof(TrySkipUpdateExploredSectors))
            ?? throw new MissingMethodException(nameof(ExplorationFastPath), nameof(TrySkipUpdateExploredSectors));

        private static readonly MethodInfo OnCellExploredMethod =
            AccessTools.Method(typeof(ExplorationFastPath), nameof(OnCellExplored))
            ?? throw new MissingMethodException(nameof(ExplorationFastPath), nameof(OnCellExplored));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            ValidateNative();
            List<CodeInstruction> code = Patcher.RequireIl(instructions, UpdateExploredSectorsIlSha256, "ExplorationManager.UpdateExploredSectors");

            // Locate the exact `_exploredSectors[num5, num6] = true;` write: get_Item(int, int), ldc.i4.1, stind.i1.
            int writeIdx = -1;
            for (int i = 2; i < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Stind_I1
                    && code[i - 1].opcode == OpCodes.Ldc_I4_1
                    && code[i - 2].operand is MethodInfo m && SameMethod(m, Fast2DGetItemMethod))
                {
                    if (writeIdx >= 0) throw new InvalidOperationException("ExplorationManager.UpdateExploredSectors: multiple cell writes found");
                    writeIdx = i;
                }
            }
            if (writeIdx < 0) throw new InvalidOperationException("ExplorationManager.UpdateExploredSectors: cell write not found");

            code.InsertRange(writeIdx + 1,
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, OnCellExploredMethod),
            ]);

            Label vanillaBody = generator.DefineLabel();
            code[0].labels.Add(vanillaBody);
            code.InsertRange(0,
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, TrySkipMethod),
                new CodeInstruction(OpCodes.Brfalse, vanillaBody),
                new CodeInstruction(OpCodes.Ret),
            ]);
            return code;
        }
    }

    public static class IsUnexploredHook
    {
        private static readonly MethodInfo IsAllExploredMethod =
            AccessTools.Method(typeof(ExplorationFastPath), nameof(IsAllExplored))
            ?? throw new MissingMethodException(nameof(ExplorationFastPath), nameof(IsAllExplored));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            ValidateNative();
            List<CodeInstruction> code = Patcher.RequireIl(instructions, IsUnexploredIlSha256, "ExplorationManager.IsUnexplored<RotRect>");
            Label vanillaBody = generator.DefineLabel();
            code[0].labels.Add(vanillaBody);
            code.InsertRange(0,
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, IsAllExploredMethod),
                new CodeInstruction(OpCodes.Brfalse, vanillaBody),
                new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Ret),
            ]);
            return code;
        }
    }
}
