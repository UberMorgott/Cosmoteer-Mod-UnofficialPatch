using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Cosmoteer.Data;
using Cosmoteer.Game;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Logic;
using Cosmoteer.Ships.Parts.UI;
using Cosmoteer.Source.Ships.Blueprints;
using Halfling.Geometry;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Evaluates the exact native UIToggle leaf without a delegate invocation. Every value remains live. Harmony patch
/// installation during a validated update is unsupported: direct calls can be inlined. Patches between updates are
/// checked before another interval opens; outside it the original interface/delegate path is used.
/// </summary>
internal static class BlueprintToggleEvaluation
{
    private const int ReadyLeaf = 1 << 0;
    private const int ReadySkip = 1 << 1;
    private const int ReadySmoothed = 1 << 2;
    private const int ReadyThermal = 1 << 3;
    private const int ReadyAtlas = 1 << 4;
    private const int ReadyD3d = 1 << 5;
    private const int ReadyCrew = 1 << 6;
    private const int ReadyQuadColor = 1 << 7;
    private const int ReadyRoof = 1 << 8;
    private const int ReadyStay = 1 << 9;
    private const int ReadyExploration = 1 << 10;

    private static readonly Version ExpectedHarmonyVersion = new(2, 4, 2, 0);
    private const int ExpectedHarmonyStateVersion = 102;
    private const string ConcurrentChangeReason = "Harmony state changed during foreign-owner scan";

    private static readonly object? HarmonyLocker;
    private static readonly Dictionary<MethodBase, byte[]>? HarmonyState;

    [ThreadStatic] private static bool _validatedUpdate;
    private static MethodBase[]? _dependencies;
    private static bool _nativeValidated;
    private static bool _nativeRejected;
    private static bool _loggedActive;
    private static bool _loggedRejected;

    // Cache fields: read/written under HarmonyLocker (state checked under HarmonyLocker -> HarmonyState).
    private static long _cacheGeneration = 1;
    private static bool _hasCache;
    private static long _cachedGen;
    private static int _cachedReadyMask;
    private static KeyValuePair<MethodBase, byte[]>[] _snapshot = [];
    private static bool _cachedLeaf;
    private static bool _cachedSkip;
    private static bool _cachedSmoothed;
    private static readonly string?[] CachedReasons = new string?[8];
    private static long _scanCount;

    private static Func<IEnumerable<MethodBase>>? _getPatchedMethodsOverride;

    static BlueprintToggleEvaluation()
    {
        (HarmonyLocker, HarmonyState) = ResolveHarmonyState();
    }

    internal static bool IsValidatedUpdate => _validatedUpdate;
    internal static bool CacheSupported => HarmonyLocker != null && HarmonyState != null;
    internal static long ScanCount => Volatile.Read(ref _scanCount);
    internal static bool HasValidCache =>
        Volatile.Read(ref _hasCache) && Volatile.Read(ref _cacheGeneration) == Volatile.Read(ref _cachedGen);

    internal static void OverrideGetPatchedMethods(Func<IEnumerable<MethodBase>>? provider) =>
        _getPatchedMethodsOverride = provider;

    /// <summary>Closes the current validated interval and invalidates the cached Harmony foreign-owner scan.</summary>
    internal static void Reset()
    {
        EndValidatedUpdate();
        Interlocked.Increment(ref _cacheGeneration);
    }

    private static (object? Locker, Dictionary<MethodBase, byte[]>? State) ResolveHarmonyState()
    {
        Assembly harmonyAssembly = typeof(Harmony).Assembly;
        if (harmonyAssembly.GetName().Version != ExpectedHarmonyVersion) return (null, null);
        Type? sharedStateType = harmonyAssembly.GetType("HarmonyLib.HarmonySharedState");
        if (sharedStateType == null) return (null, null);
        // Reading actualVersion ensures HarmonySharedState's static ctor has initialized `state`.
        if (AccessTools.Field(sharedStateType, "actualVersion")?.GetValue(null) is not int actualVersion
            || actualVersion != ExpectedHarmonyStateVersion)
            return (null, null);
        object? locker = AccessTools.Field(typeof(PatchProcessor), "locker")?.GetValue(null);
        Dictionary<MethodBase, byte[]>? state =
            AccessTools.Field(sharedStateType, "state")?.GetValue(null) as Dictionary<MethodBase, byte[]>;
        if (locker == null || state == null) return (null, null);
        return (locker, state);
    }

    private struct ScanResult
    {
        public bool Leaf;
        public bool Skip;
        public bool Smoothed;
        public string? LeafForeign;
        public string? SkipForeign;
        public string? SmoothedForeign;
        public string? ThermalReason;
        public string? AtlasReason;
        public string? D3dReason;
        public string? CrewReason;
        public string? QuadColorReason;
        public string? RoofReason;
        public string? StayReason;
        public string? ExplorationReason;
        public Exception? Error;
    }

    /// <summary>
    /// Opens the interval for this specialization and for <see cref="BlueprintToggleUpdates"/>, each only while no foreign
    /// Harmony owner patches one of its read dependencies. One pass over the patched methods serves both, and also opens
    /// <see cref="SmoothedActiveSet"/>'s frame and refreshes <see cref="ThermalValueCoalesce"/>'s, <see cref="AtlasRangeUpload"/>'s, <see cref="D3D11StateCache"/>'s,
    /// <see cref="CrewQuadRangeUpload"/>'s, <see cref="ManagedQuadColorFastPath"/>'s, <see cref="RoofSetupSkip"/>'s,
    /// <see cref="ColorUpdateStayRegistered"/>'s and <see cref="ExplorationFastPath"/>'s foreign-owner state.
    /// </summary>
    public static void BeginValidatedUpdate()
    {
        _validatedUpdate = false;
        BlueprintToggleUpdates.EndFrame();
        SmoothedActiveSet.EndFrame();

        bool leaf = !_nativeRejected;
        if (leaf && !_nativeValidated)
        {
            try
            {
                ValidateNativeDependencies();
            }
            catch (Exception ex)
            {
                _nativeRejected = true;
                Reject(ex.Message);
                leaf = false;
            }
        }

        int readyMask = (leaf ? ReadyLeaf : 0)
            | (BlueprintToggleUpdates.Ready ? ReadySkip : 0)
            | (SmoothedActiveSet.Ready ? ReadySmoothed : 0)
            | (ThermalValueCoalesce.Ready ? ReadyThermal : 0)
            | (AtlasRangeUpload.Ready ? ReadyAtlas : 0)
            | (D3D11StateCache.Ready ? ReadyD3d : 0)
            | (CrewQuadRangeUpload.Ready ? ReadyCrew : 0)
            | (ManagedQuadColorFastPath.Ready ? ReadyQuadColor : 0)
            | (RoofSetupSkip.Ready ? ReadyRoof : 0)
            | (ColorUpdateStayRegistered.Ready ? ReadyStay : 0)
            | (ExplorationFastPath.Ready ? ReadyExploration : 0);
        if (readyMask == 0) return;

        object? locker = HarmonyLocker;
        Dictionary<MethodBase, byte[]>? state = HarmonyState;
        if (locker != null && state != null)
        {
            BeginValidatedUpdateCached(readyMask, locker, state);
            return;
        }

        ScanResult result = RunFullScan(readyMask);
        ApplyFullScanOutcome(readyMask, in result);
    }

    private static void BeginValidatedUpdateCached(int readyMask, object locker, Dictionary<MethodBase, byte[]> state)
    {
        bool cacheHit = false;
        bool hitLeaf = false;
        bool hitSkip = false;
        bool hitSmoothed = false;
        string? hitThermal = null;
        string? hitAtlas = null;
        string? hitD3d = null;
        string? hitCrew = null;
        string? hitQuadColor = null;
        string? hitRoof = null;
        string? hitStay = null;
        string? hitExploration = null;
        ScanResult scan = default;
        bool mismatch = false;

        lock (locker)
        {
            long gen = Volatile.Read(ref _cacheGeneration);
            KeyValuePair<MethodBase, byte[]>[]? pending = null;
            lock (state)
            {
                if (_hasCache && gen == _cachedGen && readyMask == _cachedReadyMask && MatchesSnapshot(state, _snapshot))
                {
                    cacheHit = true;
                    hitLeaf = _cachedLeaf;
                    hitSkip = _cachedSkip;
                    hitSmoothed = _cachedSmoothed;
                    hitThermal = CachedReasons[0];
                    hitAtlas = CachedReasons[1];
                    hitD3d = CachedReasons[2];
                    hitCrew = CachedReasons[3];
                    hitQuadColor = CachedReasons[4];
                    hitRoof = CachedReasons[5];
                    hitStay = CachedReasons[6];
                    hitExploration = CachedReasons[7];
                }
                else
                {
                    pending = CaptureSnapshot(state);
                }
            }

            if (!cacheHit)
            {
                // Release `state` before calling Harmony APIs while keeping `locker` held (Monitor is re-entrant),
                // strictly preserving Harmony's PatchProcessor.locker -> HarmonySharedState.state lock order.
                scan = RunFullScan(readyMask);
                if (scan.Error != null)
                {
                    Volatile.Write(ref _hasCache, false);
                    _snapshot = [];
                }
                else
                {
                    lock (state)
                    {
                        if (Volatile.Read(ref _cacheGeneration) == gen && MatchesSnapshot(state, pending!))
                        {
                            _snapshot = pending!;
                            Volatile.Write(ref _cachedGen, gen);
                            _cachedReadyMask = readyMask;
                            _cachedLeaf = scan.Leaf;
                            _cachedSkip = scan.Skip;
                            _cachedSmoothed = scan.Smoothed;
                            CachedReasons[0] = scan.ThermalReason;
                            CachedReasons[1] = scan.AtlasReason;
                            CachedReasons[2] = scan.D3dReason;
                            CachedReasons[3] = scan.CrewReason;
                            CachedReasons[4] = scan.QuadColorReason;
                            CachedReasons[5] = scan.RoofReason;
                            CachedReasons[6] = scan.StayReason;
                            CachedReasons[7] = scan.ExplorationReason;
                            Volatile.Write(ref _hasCache, true);
                        }
                        else
                        {
                            Volatile.Write(ref _hasCache, false);
                            _snapshot = [];
                            mismatch = true;
                        }
                    }
                }
            }
        }

        if (cacheHit)
        {
            ApplyResults(readyMask, hitLeaf, hitSkip, hitSmoothed,
                hitThermal, hitAtlas, hitD3d, hitCrew, hitQuadColor, hitRoof, hitStay, hitExploration);
            return;
        }

        if (mismatch)
        {
            ApplyResults(readyMask, leaf: false, skip: false, smoothed: false,
                ConcurrentChangeReason, ConcurrentChangeReason, ConcurrentChangeReason, ConcurrentChangeReason,
                ConcurrentChangeReason, ConcurrentChangeReason, ConcurrentChangeReason, ConcurrentChangeReason);
            return;
        }

        ApplyFullScanOutcome(readyMask, in scan);
    }

    private static bool MatchesSnapshot(Dictionary<MethodBase, byte[]> state, KeyValuePair<MethodBase, byte[]>[] snapshot)
    {
        if (state.Count != snapshot.Length) return false;
        int i = 0;
        foreach (KeyValuePair<MethodBase, byte[]> kv in state)
        {
            KeyValuePair<MethodBase, byte[]> expected = snapshot[i++];
            if (!ReferenceEquals(kv.Key, expected.Key) || !ReferenceEquals(kv.Value, expected.Value)) return false;
        }
        return true;
    }

    private static KeyValuePair<MethodBase, byte[]>[] CaptureSnapshot(Dictionary<MethodBase, byte[]> state)
    {
        if (state.Count == 0) return [];
        var snapshot = new KeyValuePair<MethodBase, byte[]>[state.Count];
        int i = 0;
        foreach (KeyValuePair<MethodBase, byte[]> kv in state)
            snapshot[i++] = kv;
        return snapshot;
    }

    private static ScanResult RunFullScan(int readyMask)
    {
        Interlocked.Increment(ref _scanCount);
        bool leaf = (readyMask & ReadyLeaf) != 0;
        bool skip = (readyMask & ReadySkip) != 0;
        bool smoothed = (readyMask & ReadySmoothed) != 0;
        bool thermalCoalesce = (readyMask & ReadyThermal) != 0;
        bool atlas = (readyMask & ReadyAtlas) != 0;
        bool d3dCache = (readyMask & ReadyD3d) != 0;
        bool crewUpload = (readyMask & ReadyCrew) != 0;
        bool quadColor = (readyMask & ReadyQuadColor) != 0;
        bool roofSkip = (readyMask & ReadyRoof) != 0;
        bool stayRegistered = (readyMask & ReadyStay) != 0;
        bool exploration = (readyMask & ReadyExploration) != 0;

        ScanResult result = default;
        try
        {
            IEnumerable<MethodBase> patchedMethods = _getPatchedMethodsOverride != null
                ? _getPatchedMethodsOverride()
                : Harmony.GetAllPatchedMethods();
            // Enumerate patched methods once, rather than allocating a patch-info snapshot for every unpatched getter.
            foreach (MethodBase patched in patchedMethods)
            {
                bool leafDependency = leaf && IsReadDependency(patched);
                bool skipDependency = skip && BlueprintToggleUpdates.IsDependency(patched);
                bool smoothedDependency = smoothed && SmoothedActiveSet.IsDependency(patched);
                bool thermalCoalesceDependency = thermalCoalesce && ThermalValueCoalesce.IsDependency(patched);
                bool atlasDependency = atlas && AtlasRangeUpload.IsDependency(patched);
                bool d3dCacheDependency = d3dCache && D3D11StateCache.IsDependency(patched);
                bool crewUploadDependency = crewUpload && CrewQuadRangeUpload.IsDependency(patched);
                bool quadColorDependency = quadColor && ManagedQuadColorFastPath.IsDependency(patched);
                bool roofSkipDependency = roofSkip && RoofSetupSkip.IsDependency(patched);
                bool stayRegisteredDependency = stayRegistered && ColorUpdateStayRegistered.IsDependency(patched);
                bool explorationDependency = exploration && ExplorationFastPath.IsDependency(patched);
                if (!leafDependency && !skipDependency && !smoothedDependency && !thermalCoalesceDependency
                    && !atlasDependency && !d3dCacheDependency && !crewUploadDependency && !quadColorDependency
                    && !roofSkipDependency && !stayRegisteredDependency && !explorationDependency)
                    continue;
                Patches? patches = Harmony.GetPatchInfo(patched);
                if (patches == null) throw new InvalidOperationException("Patch information disappeared for " + patched);
                foreach (string owner in patches.Owners)
                {
                    if (owner == Patcher.HarmonyId) continue;
                    string reason = "foreign Harmony owner " + owner + " on " + patched.DeclaringType?.FullName + "." + patched.Name;
                    if (leafDependency)
                    {
                        result.LeafForeign = reason;
                        leaf = false;
                    }
                    if (skipDependency)
                    {
                        result.SkipForeign = reason;
                        skip = false;
                    }
                    if (smoothedDependency)
                    {
                        result.SmoothedForeign = reason;
                        smoothed = false;
                    }
                    if (thermalCoalesceDependency)
                    {
                        result.ThermalReason = reason;
                        thermalCoalesce = false;
                    }
                    if (atlasDependency)
                    {
                        result.AtlasReason = reason;
                        atlas = false;
                    }
                    if (d3dCacheDependency)
                    {
                        result.D3dReason = reason;
                        d3dCache = false;
                    }
                    if (crewUploadDependency)
                    {
                        result.CrewReason = reason;
                        crewUpload = false;
                    }
                    if (quadColorDependency)
                    {
                        result.QuadColorReason = reason;
                        quadColor = false;
                    }
                    if (roofSkipDependency)
                    {
                        result.RoofReason = reason;
                        roofSkip = false;
                    }
                    if (stayRegisteredDependency)
                    {
                        result.StayReason = reason;
                        stayRegistered = false;
                    }
                    if (explorationDependency)
                    {
                        result.ExplorationReason = reason;
                        exploration = false;
                    }
                    break;
                }
                if (!leaf && !skip && !smoothed && !thermalCoalesce && !atlas && !d3dCache && !crewUpload
                    && !quadColor && !roofSkip && !stayRegistered && !exploration)
                    break;
            }
        }
        catch (Exception ex)
        {
            result.Error = ex;
        }
        result.Leaf = leaf;
        result.Skip = skip;
        result.Smoothed = smoothed;
        return result;
    }

    private static void ApplyFullScanOutcome(int readyMask, in ScanResult scan)
    {
        if (scan.LeafForeign != null && !_loggedRejected) Reject(scan.LeafForeign);
        if (scan.SkipForeign != null) BlueprintToggleUpdates.LogForeign(scan.SkipForeign);
        if (scan.SmoothedForeign != null) SmoothedActiveSet.LogForeign(scan.SmoothedForeign);

        if (scan.Error != null)
        {
            string msg = scan.Error.Message;
            if (scan.Leaf)
            {
                _nativeRejected = true;
                Reject(msg);
            }
            if (scan.Skip) BlueprintToggleUpdates.Reject(msg);
            if (scan.Smoothed) SmoothedActiveSet.Reject(msg);
            if ((readyMask & ReadyThermal) != 0) ThermalValueCoalesce.SetForeign(scan.ThermalReason ?? msg);
            if ((readyMask & ReadyAtlas) != 0) AtlasRangeUpload.SetForeign(scan.AtlasReason ?? msg);
            if ((readyMask & ReadyD3d) != 0) D3D11StateCache.SetForeign(scan.D3dReason ?? msg);
            if ((readyMask & ReadyCrew) != 0) CrewQuadRangeUpload.SetForeign(scan.CrewReason ?? msg);
            if ((readyMask & ReadyQuadColor) != 0) ManagedQuadColorFastPath.SetForeign(scan.QuadColorReason ?? msg);
            if ((readyMask & ReadyRoof) != 0) RoofSetupSkip.SetForeign(scan.RoofReason ?? msg);
            if ((readyMask & ReadyStay) != 0) ColorUpdateStayRegistered.SetForeign(scan.StayReason ?? msg);
            if ((readyMask & ReadyExploration) != 0) ExplorationFastPath.SetForeign(scan.ExplorationReason ?? msg);
            return;
        }

        ApplyResults(readyMask, scan.Leaf, scan.Skip, scan.Smoothed,
            scan.ThermalReason, scan.AtlasReason, scan.D3dReason, scan.CrewReason,
            scan.QuadColorReason, scan.RoofReason, scan.StayReason, scan.ExplorationReason);
    }

    private static void ApplyResults(
        int readyMask,
        bool leaf,
        bool skip,
        bool smoothed,
        string? thermal,
        string? atlas,
        string? d3d,
        string? crew,
        string? quadColor,
        string? roof,
        string? stay,
        string? exploration)
    {
        _validatedUpdate = leaf;
        BlueprintToggleUpdates.BeginFrame(skip);
        SmoothedActiveSet.BeginFrame(smoothed);
        if ((readyMask & ReadyThermal) != 0) ThermalValueCoalesce.SetForeign(thermal);
        if ((readyMask & ReadyAtlas) != 0) AtlasRangeUpload.SetForeign(atlas);
        if ((readyMask & ReadyD3d) != 0) D3D11StateCache.SetForeign(d3d);
        if ((readyMask & ReadyCrew) != 0) CrewQuadRangeUpload.SetForeign(crew);
        if ((readyMask & ReadyQuadColor) != 0) ManagedQuadColorFastPath.SetForeign(quadColor);
        if ((readyMask & ReadyRoof) != 0) RoofSetupSkip.SetForeign(roof);
        if ((readyMask & ReadyStay) != 0) ColorUpdateStayRegistered.SetForeign(stay);
        if ((readyMask & ReadyExploration) != 0) ExplorationFastPath.SetForeign(exploration);
    }

    public static void EndValidatedUpdate()
    {
        _validatedUpdate = false;
        BlueprintToggleUpdates.EndFrame();
        SmoothedActiveSet.EndFrame();
    }

    internal static bool SameMethodDefinition(MethodBase a, MethodBase b) =>
        a == b || (a.Module == b.Module && a.MetadataToken == b.MetadataToken);

    private static bool IsReadDependency(MethodBase patched)
    {
        foreach (MethodBase dependency in _dependencies!)
            if (SameMethodDefinition(dependency, patched)) return true;
        return false;
    }

    private static void Reject(string reason)
    {
        if (_loggedRejected) return;
        _loggedRejected = true;
        Log.Info("Blueprint toggle specialization disabled: " + reason);
    }

    public static bool Evaluate(BaseBlueprintPartNetworkPort owner)
    {
        IBlueprintComponentToggle? source = owner._rulesOperationalToggle;
        // The original evaluates Part.Rules before creating the delegate and invoking the interface, even for null source.
        PartRules rules = owner.Part!.Rules;
        if (_validatedUpdate && source?.GetType() == typeof(PartUIToggleRules))
        {
            var leaf = (PartUIToggleRules)source;
            int mode = owner.GetToggleMode(leaf.ToggleID) ?? leaf.Default;
            bool result = leaf.ToggledOnChoices?.Contains(mode) ?? mode != 0;
            if (!_loggedActive)
            {
                _loggedActive = true;
                Log.Info("Blueprint toggle specialization active: exact live UIToggle evaluation");
            }
            return result;
        }
        return source!.IsBlueprintToggleOn(rules, PortToggleMode.Get(owner, 0));
    }

    internal static void ValidateNativeDependencies()
    {
        Patcher.RequireIl(Dependencies.SelectMany(m => PatchProcessor.GetOriginalInstructions(m)),
            "807156E42F0F57C6C91D270D3B98A86F2BE1188D3770737AA721CEBAE501106A", "Blueprint UIToggle evaluation dependencies");
        _nativeValidated = true;
    }

    internal static MethodBase[] Dependencies => _dependencies ??= ReadDependencies();

    private static MethodBase[] ReadDependencies()
    {
        var roots = new List<MethodBase>
        {
            PortToggleMode.ToggleModes[0],
            AccessTools.Method(typeof(PartUIToggleRules), nameof(PartUIToggleRules.IsBlueprintToggleOn)),
        };
        // Dictionary dispatches struct comparers indirectly, so those native dependencies are explicit roots.
        foreach (Type type in new[] { typeof(PartSaveData), typeof(ID<PartRules>), typeof(ID<PartToggleGuiRules>), typeof(IntVector2) })
        {
            roots.Add(AccessTools.Method(type, nameof(GetHashCode), Type.EmptyTypes));
            // Dictionary's comparer dispatches IEquatable<T>, which can differ from the public Equals(in T) overload.
            InterfaceMapping comparer = type.GetInterfaceMap(typeof(IEquatable<>).MakeGenericType(type));
            roots.AddRange(comparer.TargetMethods);
        }
        List<MethodBase> methods = ReadClosure(roots, followFunctionPointers: false, skip: null);
        // Part.Rules is evaluated before the leaf and can itself be Harmony-patched/inlined.
        methods.Add(AccessTools.PropertyGetter(typeof(BlueprintPartComponent), nameof(BlueprintPartComponent.Part)));
        methods.Add(AccessTools.PropertyGetter(typeof(CommonBasePart), nameof(CommonBasePart.Rules)));
        return methods.Distinct().ToArray();
    }

    /// <summary>
    /// Breadth-first native call closure of <paramref name="roots"/> inside Cosmoteer/HalflingCore, in discovery order.
    /// Calls, callvirts and constructors are followed; ldftn/ldvirtftn too when <paramref name="followFunctionPointers"/>
    /// (local functions passed as delegates). <paramref name="skip"/> methods are neither added nor descended into.
    /// Any other method without a readable body throws.
    /// </summary>
    internal static List<MethodBase> ReadClosure(IEnumerable<MethodBase> roots, bool followFunctionPointers, Predicate<MethodBase>? skip)
    {
        var methods = new List<MethodBase>();
        var pending = new Queue<MethodBase>(roots);
        while (pending.Count != 0)
        {
            MethodBase method = pending.Dequeue();
            if (methods.Contains(method) || skip?.Invoke(method) == true) continue;
            if (method.GetMethodBody() == null) throw new InvalidOperationException("Unreadable native dependency " + method);
            methods.Add(method);
            foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(method))
            {
                if (instruction.operand is not MethodBase called) continue;
                bool follows = instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt || instruction.opcode == OpCodes.Newobj ||
                    (followFunctionPointers && (instruction.opcode == OpCodes.Ldftn || instruction.opcode == OpCodes.Ldvirtftn));
                if (!follows) continue;
                string? assembly = called.DeclaringType?.Assembly.GetName().Name;
                if (assembly is "Cosmoteer" or "HalflingCore") pending.Enqueue(called);
            }
        }
        return methods;
    }
}
