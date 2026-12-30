using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Installs patch groups with strict vanilla-IL preflight and per-group Harmony mod compatibility:
/// <list type="bullet">
/// <item>Every requested group's original vanilla IL and native dependencies are validated BEFORE checking foreign Harmony
/// owners. Any game-DLL drift or unexpected install failure rolls back all of this mod's patches so the game runs vanilla.</item>
/// <item>Atomic groups whose targets, dependencies, or required groups collide with a foreign Harmony owner are skipped
/// cleanly with a <c>WRN</c> log while all non-colliding groups stay active.</item>
/// </list>
///
/// Inlining: Cosmoteer.dll is ReadyToRun. Harmony detours a patched method's entry point, but precompiled callers that
/// already contain an inlined copy of it would keep the vanilla body. Those are read exactly from the image's R2R inlining
/// table (<see cref="R2RInlineInfo"/>) and re-patched with <see cref="Rejit"/>, which rebuilds them from IL so they call
/// the patched method. Shared generic code is never patched; if the table lists a generic inliner, loading is refused.
///
/// Performance patches preserve sim results and native callback behavior. Desync fixes (<see cref="PlayerMoney"/>, <see cref="MissionTrade"/>, <see cref="ForeignJobArrival"/>) change them, so
/// every MP player must run the same mod version.
/// </summary>
internal static class Patcher
{
    public const string HarmonyId = "morgott.unofficialpatch";

    [ThreadStatic]
    private static bool _preflighting;

    private static readonly List<Action> ActiveDisables = [];

    internal sealed record PatchGroup(
        string Name,
        (MethodBase Target, Type Patch)[] Patches,
        Func<IEnumerable<MethodBase>>? Dependencies = null,
        Action? ValidateNative = null,
        Action<bool>? Initialize = null,
        Action? Disable = null,
        string[]? RequiresGroups = null);

    /// <summary>
    /// Atomic patch groups in installation/initialization order:
    /// <c>ColorUpdateStayRegistered</c> and <c>SmoothedActiveSet</c> precede <c>ThermalValueCoalesce</c>;
    /// <c>ShaderConstantBoxing</c> precedes <c>D3D11StateCache</c>;
    /// <c>ConstructionFloodSkip</c> precedes <c>ContiguityAlloc</c> (both patch <c>RefreshUnderlyingPartRemoves</c>).
    /// </summary>
    internal static PatchGroup[] Groups =>
    [
        new("PortToggleMode", PortToggleMode.Targets.Select(t => ((MethodBase)t.Target, typeof(PortToggleMode))).ToArray()),
        new("BlueprintEvaluationScope", [(BlueprintEvaluationScope.Target, typeof(BlueprintEvaluationScope))]),
        new("BlueprintToggleUpdates", BlueprintToggleUpdates.Patches,
            ValidateNative: BlueprintToggleUpdates.ValidateNative,
            Initialize: static _ => _ = BlueprintToggleUpdates.Initialize(),
            Disable: BlueprintToggleUpdates.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("SmoothedActiveSet", SmoothedActiveSet.Patches,
            Dependencies: SmoothedActiveSet.Dependencies,
            ValidateNative: SmoothedActiveSet.ValidateNative,
            Initialize: static _ => _ = SmoothedActiveSet.Initialize(),
            Disable: SmoothedActiveSet.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("ColorUpdateStayRegistered", ColorUpdateStayRegistered.Patches,
            Initialize: static _ => _ = ColorUpdateStayRegistered.Initialize(),
            Disable: ColorUpdateStayRegistered.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("ThermalValueCoalesce", ThermalValueCoalesce.Patches,
            Dependencies: static () => ThermalValueCoalesce.Dependencies,
            ValidateNative: ThermalValueCoalesce.ValidateNative,
            Initialize: static retarget => _ = ThermalValueCoalesce.Initialize(retarget),
            Disable: ThermalValueCoalesce.Disable,
            RequiresGroups: ["BlueprintEvaluationScope", "ColorUpdateStayRegistered", "SmoothedActiveSet"]),
        new("AtlasRangeUpload", AtlasRangeUpload.Patches,
            Dependencies: static () => AtlasRangeUpload.Dependencies,
            ValidateNative: AtlasRangeUpload.ValidateNative,
            Initialize: static _ => _ = AtlasRangeUpload.Initialize(),
            Disable: AtlasRangeUpload.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("ShaderConstantBoxing", ShaderConstantBoxing.Targets.Select(t => ((MethodBase)t, typeof(ShaderConstantBoxing))).ToArray(),
            Dependencies: static () => ShaderConstantBoxing.Dependencies()),
        new("D3D11StateCache", D3D11StateCache.Patches,
            Dependencies: static () => D3D11StateCache.Dependencies,
            ValidateNative: D3D11StateCache.ValidateNative,
            Initialize: static _ => _ = D3D11StateCache.Initialize(),
            Disable: D3D11StateCache.Disable,
            RequiresGroups: ["BlueprintEvaluationScope", "ShaderConstantBoxing"]),
        new("CrewQuadRangeUpload", CrewQuadRangeUpload.Patches,
            Dependencies: static () => CrewQuadRangeUpload.Dependencies,
            ValidateNative: CrewQuadRangeUpload.ValidateNative,
            Initialize: static _ => _ = CrewQuadRangeUpload.Initialize(),
            Disable: CrewQuadRangeUpload.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("ManagedQuadColorFastPath", ManagedQuadColorFastPath.Patches,
            Dependencies: static () => ManagedQuadColorFastPath.Dependencies,
            ValidateNative: ManagedQuadColorFastPath.ValidateNative,
            Initialize: static _ => _ = ManagedQuadColorFastPath.Initialize(),
            Disable: ManagedQuadColorFastPath.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("RoofSetupSkip", RoofSetupSkip.Patches,
            Dependencies: static () => RoofSetupSkip.Dependencies,
            ValidateNative: RoofSetupSkip.ValidateNative,
            Initialize: static _ => _ = RoofSetupSkip.Initialize(),
            Disable: RoofSetupSkip.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("ParallelIdleParking", ParallelIdleParking.Patches,
            Initialize: static _ => _ = ParallelIdleParking.Initialize(),
            Disable: ParallelIdleParking.Disable),
        new("BeamOwnBodySkip", BeamOwnBodySkip.Patches,
            ValidateNative: BeamParallel.ValidateNative,
            Initialize: static _ => _ = BeamOwnBodySkip.Initialize(),
            Disable: BeamOwnBodySkip.Disable),
        new("ThrusterAccelerationCache", [(ThrusterAccelerationCache.Target, typeof(ThrusterAccelerationCache))]),
        new("MapNodeText", [(MapNodeText.Target, typeof(MapNodeText))]),
        new("MusicSeek", [(MusicSeek.Target, typeof(MusicSeek))]),
        new("MiniviewParticleBoxing", [(MiniviewParticleBoxing.Target, typeof(MiniviewParticleBoxing))]),
        new("RoofOpacity", [(RoofOpacity.Target, typeof(RoofOpacity))]),
        new("MultiColorMax", [(MultiColorMax.Target, typeof(MultiColorMax))]),
        new("NebulaTempList", NebulaTempList.Patches),
        new("StatusTempDispose", StatusTempDispose.Patches),
        new("BoundingPoints", BoundingPoints.Patches),
        new("HullRemovalSkip", HullRemovalSkip.Patches),
        new("DecalLookup", DecalLookup.Patches),
        new("SplitAlloc", SplitAlloc.Patches, ValidateNative: SplitAlloc.ValidateNative),
        new("SoundStopHub", SoundStopHub.Patches),
        new("SceneBucketRemove", SceneBucketRemove.Patches,
            Initialize: static _ => SceneBucketRemove.Initialize(),
            Disable: SceneBucketRemove.Disable),
        new("PhysicsToiScan", PhysicsToiScan.Patches),
        new("BroadPhaseUnBuffer", BroadPhaseUnBuffer.Patches,
            ValidateNative: BroadPhaseUnBuffer.ValidateNative,
            Disable: BroadPhaseUnBuffer.Disable),
        new("ZoomSubscribers", ZoomSubscribers.Patches),
        new("DestroyingBodySubscribers", DestroyingBodySubscribers.Patches),
        new("ConstructionFloodSkip", ConstructionFloodSkip.Patches),
        new("ContiguityAlloc", ContiguityAlloc.Patches),
        new("SubnetworkQueryIter", SubnetworkQueryIter.Patches),
        new("WeaponSightsAlloc", WeaponSightsAlloc.Patches),
        new("PoolLeakFixes", PoolLeakFixes.Patches),
        new("NonSimUpdateAlloc", NonSimUpdateAlloc.Patches),
        new("LargeMapHudOptimizations", LargeMapHudOptimizations.Patches,
            Initialize: static _ => LargeMapHudOptimizations.Initialize(),
            Disable: LargeMapHudOptimizations.Disable),
        new("ExplorationFastPath", ExplorationFastPath.Patches,
            Dependencies: static () => ExplorationFastPath.Dependencies,
            ValidateNative: ExplorationFastPath.ValidateNative,
            Initialize: static _ => _ = ExplorationFastPath.Initialize(),
            Disable: ExplorationFastPath.Disable,
            RequiresGroups: ["BlueprintEvaluationScope"]),
        new("IdleShipTickSkip", IdleShipTickSkip.Patches,
            Dependencies: static () => IdleShipTickSkip.NativeDependencies.Select(static d => (MethodBase)d.Method),
            ValidateNative: IdleShipTickSkip.ValidateNative,
            Initialize: static _ => _ = IdleShipTickSkip.Initialize(),
            Disable: IdleShipTickSkip.Disable),
        new("WorldExitLeakFixes", WorldExitLeakFixes.Patches,
            ValidateNative: WorldExitLeakFixes.ValidateNative,
            Initialize: static _ => _ = WorldExitLeakFixes.Initialize(),
            Disable: WorldExitLeakFixes.Disable),
        new("BlueprintQueryIndex", BlueprintQueryIndex.Patches,
            Dependencies: static () => BlueprintQueryIndex.NativeDependencies.Select(static d => (MethodBase)d.Method),
            ValidateNative: BlueprintQueryIndex.ValidateNative,
            Initialize: static _ => _ = BlueprintQueryIndex.Initialize(),
            Disable: BlueprintQueryIndex.Disable),
        new("RepairOverclockFix", RepairOverclockFix.Patches,
            Dependencies: static () => [RepairOverclockFix.HasAnyNonRepairsQueuedGetter]),
        new("PathingBfsPool", PathingBfsPool.Patches,
            Dependencies: static () => PathingBfsPool.Dependencies),
        new("VanillaBugFixes", VanillaBugFixes.Patches),
        new("TickBudget", TickBudget.Patches, Disable: TickBudget.Disable),
        new("FastParallelStats", FastParallelStats.Patches),
        new("PlayerMoney", [(PlayerMoney.Target, typeof(PlayerMoney)), (PlayerMoneyFlush.Target, typeof(PlayerMoneyFlush))]),
        new("MissionTrade", MissionTrade.Targets.Select(t => ((MethodBase)t.Target, typeof(MissionTrade))).ToArray()),
        new("ForeignJobArrival", [(ForeignJobArrival.Target, typeof(ForeignJobArrival))]),
        new("InputArrivalTelemetry", [(InputArrivalTelemetry.Target, typeof(InputArrivalTelemetry))]),
        new("StallTelemetry", [(StallTelemetry.Target, typeof(StallTelemetry))]),
    ];

    /// <summary>Each target and its public static Prefix / Postfix / Transpiler / Finalizer (any subset).</summary>
    internal static (MethodBase Target, Type Patch)[] Patches => Groups.SelectMany(static g => g.Patches).ToArray();

    /// <summary>True when preflight passes and every non-colliding group is installed; false after full rollback to vanilla.</summary>
    public static bool Apply() => Apply(static () => Groups);

    internal static bool Apply(PatchGroup[] groups) => Apply(() => groups);

    internal static bool Apply(Func<PatchGroup[]> resolveGroups)
    {
        var sw = Stopwatch.StartNew();
        var harmony = new Harmony(HarmonyId);
        string? retargetError = null;
        try
        {
            PatchGroup[] groups = resolveGroups();

            // 1. Preflight original vanilla IL on all requested targets & dependencies BEFORE skipping any foreign-owned group.
            PreflightVanillaIl(groups);

            // 2. Skip atomic groups colliding with any foreign Harmony owner BEFORE shared-generic retargeting / R2R planning.
            List<PatchGroup> activeGroups = FilterCompatibleGroups(groups, out int skippedGroups);
            List<(MethodBase Target, Type Patch)> activePatches = activeGroups.SelectMany(static g => g.Patches).ToList();

            lock (ActiveDisables)
            {
                ActiveDisables.Clear();
                foreach (PatchGroup group in activeGroups)
                {
                    if (group.Disable != null) ActiveDisables.Add(group.Disable);
                }
            }

            // 3. Shared generic targets only stay patched after tier-up with the retarget listener AND its per-frame fallback host.
            bool hasEvaluationScope = activeGroups.Any(static g => g.Name == "BlueprintEvaluationScope");
            if (!hasEvaluationScope)
            {
                BlueprintToggleEvaluation.Reset();
            }
            List<MethodBase> shared = activePatches.Select(static p => p.Target).Where(SharedGenericRetarget.IsShared).Distinct().ToList();
            bool retarget = shared.Count == 0
                || (hasEvaluationScope && SharedGenericRetarget.Enable(shared, out retargetError));
            if (!retarget)
            {
                retargetError ??= "BlueprintEvaluationScope skipped (no per-frame ApplyRetargetFallback host)";
                Log.Info($"{retargetError}; shared generic patches inactive: " + string.Join(", ", shared.Select(t => t.DeclaringType?.Name + "." + t.Name)));
            }
            var patches = activePatches.Where(p => retarget || !SharedGenericRetarget.IsShared(p.Target))
                .Select(p => (p.Target, p.Patch, Inliners: FindR2RInliners(p.Target))).ToList(); // pure read, before anything is patched
            var rejit = new HarmonyMethod(AccessTools.Method(typeof(Patcher), nameof(Rejit)));
            var patchedTargets = patches.Select(static p => p.Target).ToHashSet();
            var rejitted = new HashSet<MethodBase>();
            int inlinerCount = 0;
            foreach ((MethodBase target, Type patch, List<MethodBase> inliners) in patches)
            {
                harmony.Patch(target, Hook(patch, "Prefix"), Hook(patch, "Postfix"), Hook(patch, "Transpiler"), Hook(patch, "Finalizer"));
                foreach (MethodBase inliner in inliners)
                {
                    if (patchedTargets.Contains(inliner) || !rejitted.Add(inliner)) continue;
                    harmony.Patch(inliner, transpiler: rejit);
                    Log.Info($"  R2R inliner of {target.Name} patched: {inliner.DeclaringType?.FullName}.{inliner.Name}");
                    inlinerCount++;
                }
            }

            // 4. Initialize only active groups; throws (rollback) when the game changed.
            FastParallelStats.ApplyThreads();
            foreach (PatchGroup group in activeGroups)
            {
                group.Initialize?.Invoke(retarget);
            }

            Log.Info(skippedGroups == 0
                ? $"Patched {patches.Count} methods + {inlinerCount} R2R inliners in {sw.ElapsedMilliseconds} ms"
                : $"Patched {patches.Count} methods + {inlinerCount} R2R inliners ({skippedGroups} incompatible group(s) skipped) in {sw.ElapsedMilliseconds} ms");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("patch", ex);
            RollBack(() => harmony.UnpatchAll(HarmonyId));
            Log.Info("Unofficial Patch DISABLED: patches rolled back, game runs vanilla.");
            return false;
        }
    }

    /// <summary>Validates original vanilla IL for every requested group before any foreign-owner filtering.</summary>
    internal static void PreflightVanillaIl(PatchGroup[] groups)
    {
        var dummyMethod = new DynamicMethod("Patcher_Preflight", typeof(void), Type.EmptyTypes, typeof(Patcher).Module, skipVisibility: true);
        ILGenerator dummyIl = dummyMethod.GetILGenerator();
        bool previous = _preflighting;
        _preflighting = true;
        try
        {
            foreach (PatchGroup group in groups)
            {
                if (group.Patches.Length == 0) continue;
                group.ValidateNative?.Invoke();
                foreach ((MethodBase target, Type patch) in group.Patches)
                {
                    MethodInfo? transpiler = patch.GetMethod("Transpiler", BindingFlags.Public | BindingFlags.Static);
                    if (transpiler == null) continue;
                    List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(target);
                    ParameterInfo[] parameters = transpiler.GetParameters();
                    object[] args = new object[parameters.Length];
                    for (int i = 0; i < parameters.Length; i++)
                    {
                        Type paramType = parameters[i].ParameterType;
                        if (paramType.IsAssignableFrom(typeof(List<CodeInstruction>)))
                        {
                            args[i] = original;
                        }
                        else if (paramType.IsAssignableFrom(target.GetType()) || paramType == typeof(MethodBase))
                        {
                            args[i] = target;
                        }
                        else if (paramType == typeof(ILGenerator))
                        {
                            args[i] = dummyIl;
                        }
                        else
                        {
                            throw new NotSupportedException($"Unsupported transpiler parameter {paramType.FullName} on {patch.Name}.Transpiler");
                        }
                    }

                    object? result;
                    try
                    {
                        result = transpiler.Invoke(null, args);
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException != null)
                    {
                        ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                        throw;
                    }

                    if (result is IEnumerable<CodeInstruction> output)
                    {
                        foreach (CodeInstruction _ in output)
                        {
                        }
                    }
                }
            }
        }
        finally
        {
            _preflighting = previous;
        }
    }

    /// <summary>Filters out atomic groups whose targets, dependencies, or required groups collide with a foreign Harmony owner.</summary>
    internal static List<PatchGroup> FilterCompatibleGroups(PatchGroup[] groups, out int skippedCount)
    {
        MethodBase[] allPatched = Harmony.GetAllPatchedMethods().ToArray();
        var skipped = new Dictionary<string, (MethodBase Method, string Owner)>(StringComparer.Ordinal);

        foreach (PatchGroup group in groups)
        {
            if (group.Patches.Length == 0) continue;
            if (FindGroupForeignCollision(group, allPatched, out MethodBase? method, out string? owner))
            {
                skipped[group.Name] = (method!, owner!);
                Log.Warn($"Skipping patch group {group.Name}: foreign Harmony owner '{owner}' on {FormatMethod(method!)}");
            }
        }

        bool changed;
        do
        {
            changed = false;
            foreach (PatchGroup group in groups)
            {
                if (group.Patches.Length == 0 || skipped.ContainsKey(group.Name) || group.RequiresGroups == null) continue;
                foreach (string required in group.RequiresGroups)
                {
                    if (!skipped.TryGetValue(required, out (MethodBase Method, string Owner) cause)) continue;
                    skipped[group.Name] = cause;
                    Log.Warn($"Skipping patch group {group.Name}: required group {required} skipped (foreign Harmony owner '{cause.Owner}' on {FormatMethod(cause.Method)})");
                    changed = true;
                    break;
                }
            }
        }
        while (changed);

        skippedCount = skipped.Count;
        var active = new List<PatchGroup>(groups.Length);
        foreach (PatchGroup group in groups)
        {
            if (group.Patches.Length > 0 && !skipped.ContainsKey(group.Name))
            {
                active.Add(group);
            }
        }
        return active;
    }

    private static bool FindGroupForeignCollision(PatchGroup group, MethodBase[] allPatched, out MethodBase? collidingMethod, out string? foreignOwner)
    {
        foreach ((MethodBase target, _) in group.Patches)
        {
            if (FindForeignOwner(target, allPatched) is { } owner)
            {
                collidingMethod = target;
                foreignOwner = owner;
                return true;
            }
        }

        if (group.Dependencies != null)
        {
            foreach (MethodBase dep in group.Dependencies())
            {
                if (FindForeignOwner(dep, allPatched) is { } owner)
                {
                    collidingMethod = dep;
                    foreignOwner = owner;
                    return true;
                }
            }
        }

        collidingMethod = null;
        foreignOwner = null;
        return false;
    }

    /// <summary>Inspects all Harmony 2.4.2 hook kinds on <paramref name="method"/> for any owner other than <see cref="HarmonyId"/>.</summary>
    internal static string? FindForeignOwner(MethodBase method)
    {
        Patches? info = Harmony.GetPatchInfo(method);
        if (info == null) return null;
        return FindForeignOwner(info.Prefixes)
            ?? FindForeignOwner(info.Postfixes)
            ?? FindForeignOwner(info.Transpilers)
            ?? FindForeignOwner(info.Finalizers)
            ?? FindForeignOwner(info.InnerPrefixes)
            ?? FindForeignOwner(info.InnerPostfixes);
    }

    private static string? FindForeignOwner(MethodBase method, MethodBase[] allPatched)
    {
        if (FindForeignOwner(method) is { } direct) return direct;
        if (!SharedGenericRetarget.IsShared(method)) return null;
        foreach (MethodBase patched in allPatched)
        {
            if (!SharedGenericRetarget.SharesCode(method, patched)) continue;
            if (FindForeignOwner(patched) is { } sharedOwner) return sharedOwner;
        }
        return null;
    }

    private static string? FindForeignOwner(IReadOnlyCollection<Patch>? patches)
    {
        if (patches == null) return null;
        foreach (Patch patch in patches)
        {
            if (patch.owner != HarmonyId) return patch.owner ?? "<unknown>";
        }
        return null;
    }

    private static string FormatMethod(MethodBase method) =>
        method.DeclaringType != null ? method.DeclaringType.FullName + "." + method.Name : method.Name;

    private static HarmonyMethod? Hook(Type patch, string name) =>
        patch.GetMethod(name, BindingFlags.Public | BindingFlags.Static) is { } m ? new HarmonyMethod(m) : null;

    /// <summary>Undoes every patch of this mod; throws if any is still installed afterwards (game is then not vanilla).</summary>
    internal static void RollBack(Action unpatchAll)
    {
        BlueprintToggleEvaluation.Reset();
        Action[] disables;
        lock (ActiveDisables)
        {
            disables = ActiveDisables.ToArray();
            ActiveDisables.Clear();
        }
        foreach (Action disable in disables)
        {
            disable();
        }
        // Before unpatching: no compile callback may forward a detour that is being removed.
        if (!SharedGenericRetarget.Disable()) Log.Info("Unofficial Patch: shared generic retarget listener could not be removed (inert).");
        List<MethodBase> sharedOurs = Harmony.GetAllPatchedMethods()
            .Where(m => SharedGenericRetarget.IsShared(m) && Harmony.GetPatchInfo(m)?.Owners.Contains(HarmonyId) == true)
            .ToList();
        try
        {
            unpatchAll();
        }
        catch (Exception ex)
        {
            Log.Error("unpatch", ex);
        }
        List<Exception>? restoreErrors = null;
        foreach (MethodBase target in sharedOurs)
        {
            try
            {
                _ = SharedGenericRetarget.RestoreIfUnpatched(target);
            }
            catch (Exception ex)
            {
                Log.Error("unpatch-restore", ex);
                (restoreErrors ??= []).Add(ex);
            }
        }
        if (Harmony.HasAnyPatches(HarmonyId))
        {
            Log.Info("Unofficial Patch ERROR: rollback incomplete, some patches remain; game is NOT vanilla. Remove or update the mod.");
            throw new InvalidOperationException("patches of " + HarmonyId + " still present after UnpatchAll");
        }
        if (restoreErrors != null)
        {
            Log.Info("Unofficial Patch ERROR: rollback incomplete, shared generic detours could not be restored; game is NOT vanilla. Remove or update the mod.");
            throw new InvalidOperationException("shared generic detours of " + HarmonyId + " still present after UnpatchAll", new AggregateException(restoreErrors));
        }
    }

    /// <summary>Test seam for the per-family unpatch of <see cref="ApplyRetargetFallback"/>.</summary>
    private static Action<MethodBase>? _unpatchFamilyOverride;

    internal static void OverrideUnpatchFamily(Action<MethodBase>? unpatch) => _unpatchFamilyOverride = unpatch;

    /// <summary>
    /// Called once per frame before the update (<see cref="BlueprintEvaluationScope"/>), never from a JIT callback: removes this
    /// mod's patch from every shared generic target whose recompiled body could not be retargeted (alias or failure), so it runs
    /// vanilla consistently. These are performance-only patches, so removing them keeps sim results identical. If a removal
    /// fails, the remaining failed families are still removed (best effort) and the frame fails through the game's own fatal
    /// path (exception out of Director.DoUpdate → GenericApp.OnUnhandledException: crash log, error dialog, exit). No full
    /// rollback: that would drop the multiplayer desync fixes mid-session and the peers would run different rules.
    /// </summary>
    internal static void ApplyRetargetFallback()
    {
        if (!SharedGenericRetarget.Failed) return;
        Action<MethodBase> unpatch = _unpatchFamilyOverride ?? (target =>
        {
            new Harmony(HarmonyId).Unpatch(target, HarmonyPatchType.All, HarmonyId);
            _ = SharedGenericRetarget.RestoreIfUnpatched(target);
        });
        List<Exception>? errors = null;
        foreach (MethodBase target in SharedGenericRetarget.TakeFailed())
        {
            try
            {
                unpatch(target);
                Log.Info($"Shared generic patch {target.DeclaringType?.Name}.{target.Name} could not follow recompilation (another detour on the same code); unpatched, runs vanilla.");
            }
            catch (Exception ex)
            {
                Log.Error("retarget-fallback", ex);
                (errors ??= []).Add(ex);
            }
        }
        if (errors == null) return;
        if (!SharedGenericRetarget.Disable()) Log.Info("Unofficial Patch: shared generic retarget listener could not be removed (inert).");
        Log.Info("Unofficial Patch FATAL: a shared generic patch could not be removed after recompilation; stopping the game.");
        throw new InvalidOperationException("Unofficial Patch: failed to remove a shared generic patch that no longer intercepts its recompiled code", new AggregateException(errors));
    }
    /// <summary>Unchanged IL: patching alone recompiles the method without its stale inlined copy.</summary>
    public static IEnumerable<CodeInstruction> Rejit(IEnumerable<CodeInstruction> instructions) => instructions;

    /// <summary>
    /// Whole body must be exactly the vanilla IL the patch was written against (opcodes, operands, labels, exception blocks),
    /// else throws so Patcher rolls back to vanilla. Compared by SHA-256 of Harmony's instruction listing, with labels
    /// renumbered by first use (Harmony's label ids depend on what else is patched into the same method).
    /// </summary>
    internal static List<CodeInstruction> RequireIl(IEnumerable<CodeInstruction> instructions, string sha256, string method)
    {
        List<CodeInstruction> code = instructions.ToList();
        var ids = new Dictionary<Label, int>();
        string Id(Label l) => "L" + (ids.TryGetValue(l, out int n) ? n : ids[l] = ids.Count);
        // Operands such as ldc.r4 3.4E+38 format by the current culture (the game does not fix it); hash must not.
        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        string listing;
        try
        {
            listing = Listing();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
        string Listing() => string.Join("\n", code.Select(ci =>
            string.Join(",", ci.labels.Select(Id)) + ": "
            + new CodeInstruction(ci.opcode, ci.operand switch
            {
                Label l => Id(l),
                Label[] ls => string.Join(",", ls.Select(Id)),
                _ => ci.operand,
            })
            + " " + string.Join(",", ci.blocks.Select(b => b.blockType))));
        string actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(listing)));
        if (actual != sha256)
        {
            throw new InvalidOperationException($"{method} IL changed (sha256 {actual}):\n  " + listing.Replace("\n", "\n  "));
        }
        return code;
    }

    /// <summary>
    /// Stops the JIT from inlining <paramref name="method"/> into code compiled later (e.g. a patched caller rebuilt from
    /// IL), so such callers reach its detour. Already compiled inlined copies are not affected.
    /// </summary>
    internal static bool TryDisableInlining(MethodBase method, out string? error)
    {
        if (_preflighting)
        {
            error = null;
            return true;
        }
        return TryDisableInlining(typeof(Harmony).Assembly.GetType("MonoMod.Core.Platforms.PlatformTriple"), method, out error);
    }

    internal static bool TryDisableInlining(Type? platformType, MethodBase method, out string? error)
    {
        try
        {
            object? platform = platformType?.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            MethodInfo? disable = platformType?.GetMethod("TryDisableInlining", BindingFlags.Public | BindingFlags.Instance, null, [typeof(MethodBase)], null);
            if (platform == null || disable?.ReturnType != typeof(bool) || disable.Invoke(platform, [method]) is not true)
            {
                error = "Installed MonoMod cannot disable future inlining of " + method;
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = "MonoMod DisableInlining failed for " + method + ": " + (ex.InnerException ?? ex).Message;
            return false;
        }
    }

    /// <summary>Precompiled methods in the target module containing an inlined copy of <paramref name="patched"/>. Throws if unsafe.</summary>
    internal static List<MethodBase> FindR2RInliners(MethodBase patched)
    {
        Module module = patched.Module;
        var result = new List<MethodBase>();
        Dictionary<int, List<int>>? table = R2RInlineInfo.Read(module.Assembly.Location);
        if (table == null || !table.TryGetValue(R2RInlineInfo.Rid(patched), out List<int>? inlinerRids))
        {
            return result; // pure IL image, or nothing inlined it ahead of time
        }
        foreach (int rid in new HashSet<int>(inlinerRids))
        {
            MethodBase inliner = module.ResolveMethod(0x06000000 | rid)
                ?? throw new InvalidOperationException($"cannot resolve inliner RID {rid}");
            if (inliner.ContainsGenericParameters)
            {
                throw new NotSupportedException($"{inliner.DeclaringType?.FullName}.{inliner.Name} is shared generic code; refusing to patch it");
            }
            result.Add(inliner);
        }
        return result;
    }
}
