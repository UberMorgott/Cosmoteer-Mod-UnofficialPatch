using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.GalaxyMap;
using Cosmoteer.Game.Gui;
using Cosmoteer.Localization;
using Cosmoteer.Modes.Career.Missions;
using Cosmoteer.Ships;
using Cosmoteer.Simulation;
using Cosmoteer.Simulation.Doodads;
using Halfling;
using Halfling.Pooling;
using Halfling.Timing;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates four per-frame HUD and large-map hot spots with zero visual or behavioral change (100% lockstep MP-safe;
/// UI-only / local cache):
/// <list type="number">
/// <item><c>Minimap.OnUpdateMinimap</c>: replaces the <c>TempList&lt;ObjectIndicatorSource&gt;</c> stale-widget set
/// (<c>tempList2.Remove(item)</c> = <c>O(M²)</c>/frame) with a pooled <c>TempHashSet&lt;ObjectIndicatorSource&gt;</c>
/// populated via <c>Dictionary.KeyCollection.Enumerator</c> (<c>O(M)</c>, zero enumerator boxing), preserving exact
/// widget update order, removal, and <c>finally</c> disposal.</item>
/// <item><c>GameGui.UpdateIndicators</c>: guards <c>_alreadySeenIndicators.RemoveAll(...)</c> on
/// <c>_alreadySeenIndicators.Count &gt; 0</c> so idle frames with 0 tracked seen indicators skip the predicate delegate
/// allocation and scan.</item>
/// <item><c>ObjectIndicator.Update</c>: caches the formatted off-screen distance string per <c>ObjectIndicator</c>
/// instance keyed by exact <c>float</c> bits (<see cref="BitConverter.SingleToInt32Bits"/>), resolved format string,
/// current <see cref="CultureInfo"/>, and <c>Strings</c> language / reload generation, preserving text clearing and
/// color updates identically to vanilla.</item>
/// <item><c>MissionManager.ExpireMissionAssociationCaches</c>: tracks the earliest cached <c>LastGetTime</c> across all
/// three association caches (and every write/clear path) so expiry skips full dictionary scans until the 10-second
/// threshold can actually expire an entry.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_LARGE_MAP_HUD=0</c>.
/// </summary>
internal static class LargeMapHudOptimizations
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_LARGE_MAP_HUD"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string MinimapOnUpdateMinimapIlSha256 = "0A517099A39633566936298E5F8C5A95B3C13B1FA96F760D93CC757252E58457";
    private const string GameGuiUpdateIndicatorsIlSha256 = "5314FF696324964CA65528EF5F036100A2D4D531E96658556676F7750321416F";
    private const string ObjectIndicatorUpdateIlSha256 = "126925BAC33175D715F5F9FAFEC6386D788D5AC8B87509A0C7EFC4D20B50F8EE";
    private const string MissionExpireCachesIlSha256 = "17526D571FC4C9D17A66A1BD0FDA2A670FA1562936AF0B8640D6D30014DE35F0";
    private const string MissionExpireCacheGenericIlSha256 = "0C2C66BAF84AD11028C2312753D3628E3FE3B395FD7A33259DC8EC9EFAE52EF2";
    private const string MissionClearCachesIlSha256 = "1ED3E39533562DEAF98407616CDFA2EA010A38F011F188ED6591E5E0CCF76872";
    private const string MissionGetShipAssociationIlSha256 = "DB0804207ED30E7622568BAF6C2D1A0803DFBEC0FB263B0D290ECC3C854A161F";
    private const string MissionGetPoiAssociationIlSha256 = "9CAD681F0B8E7E4A3FACFFB4C93E5EFB27BCD65EA73A1EAE926058AFB66A4E8C";
    private const string MissionGetNodeAssociationIlSha256 = "5BA3068AE3257DD54665AA164D2E0CF35E717F78F1843923FF5B70584B6C6AF4";

    internal static readonly MethodInfo MinimapOnUpdateMinimap = Require(typeof(Minimap), "OnUpdateMinimap");
    internal static readonly MethodInfo GameGuiUpdateIndicators = Require(typeof(GameGui), nameof(GameGui.UpdateIndicators));
    internal static readonly MethodInfo ObjectIndicatorUpdate = Require(typeof(ObjectIndicator), nameof(ObjectIndicator.Update));
    internal static readonly MethodInfo MissionExpireCaches = Require(typeof(MissionManager), nameof(MissionManager.ExpireMissionAssociationCaches));
    internal static readonly MethodInfo MissionClearCaches = Require(typeof(MissionManager), "ClearAssociateCaches");
    internal static readonly MethodInfo MissionGetShipAssociation = Require(
        typeof(MissionManager), nameof(MissionManager.GetMissionAssociation), [typeof(MetaShip), typeof(Mission).MakeByRefType()]);
    internal static readonly MethodInfo MissionGetPoiAssociation = Require(
        typeof(MissionManager), nameof(MissionManager.GetMissionAssociation), [typeof(POIDoodad), typeof(Mission).MakeByRefType()]);
    internal static readonly MethodInfo MissionGetNodeAssociation = Require(
        typeof(MissionManager), nameof(MissionManager.GetMissionAssociation), [typeof(MapNode), typeof(Mission).MakeByRefType()]);

    internal static readonly (MethodInfo Target, string IlSha256)[] Targets =
    [
        (MinimapOnUpdateMinimap, MinimapOnUpdateMinimapIlSha256),
        (GameGuiUpdateIndicators, GameGuiUpdateIndicatorsIlSha256),
        (ObjectIndicatorUpdate, ObjectIndicatorUpdateIlSha256),
        (MissionExpireCaches, MissionExpireCachesIlSha256),
        (MissionClearCaches, MissionClearCachesIlSha256),
        (MissionGetShipAssociation, MissionGetShipAssociationIlSha256),
        (MissionGetPoiAssociation, MissionGetPoiAssociationIlSha256),
        (MissionGetNodeAssociation, MissionGetNodeAssociationIlSha256),
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? Targets.Select(t => ((MethodBase)t.Target, typeof(LargeMapHudOptimizations))).ToArray()
        : [];

    private static readonly MethodInfo AllocMinimapKeySet =
        (AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(AllocKeySet))
            ?? throw new MissingMethodException(nameof(LargeMapHudOptimizations), nameof(AllocKeySet)))
        .MakeGenericMethod(
            typeof(Minimap).GetNestedType("MinimapWidget", BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new MissingMemberException(typeof(Minimap).FullName, "MinimapWidget"));

    private static readonly MethodInfo TempHashSetDispose =
        AccessTools.Method(typeof(TempHashSet<ObjectIndicatorSource>), nameof(IDisposable.Dispose))
        ?? throw new MissingMethodException(typeof(TempHashSet<ObjectIndicatorSource>).FullName, nameof(IDisposable.Dispose));

    private static readonly MethodInfo HashSetRemove =
        AccessTools.Method(typeof(HashSet<ObjectIndicatorSource>), nameof(HashSet<ObjectIndicatorSource>.Remove), [typeof(ObjectIndicatorSource)])
        ?? throw new MissingMethodException(typeof(HashSet<ObjectIndicatorSource>).FullName, nameof(HashSet<ObjectIndicatorSource>.Remove));

    private static readonly MethodInfo HashSetGetEnumerator =
        AccessTools.Method(typeof(HashSet<ObjectIndicatorSource>), nameof(HashSet<ObjectIndicatorSource>.GetEnumerator), Type.EmptyTypes)
        ?? throw new MissingMethodException(typeof(HashSet<ObjectIndicatorSource>).FullName, nameof(HashSet<ObjectIndicatorSource>.GetEnumerator));

    private static readonly MethodInfo HashSetEnumCurrent =
        AccessTools.PropertyGetter(typeof(HashSet<ObjectIndicatorSource>.Enumerator), nameof(HashSet<ObjectIndicatorSource>.Enumerator.Current))
        ?? throw new MissingMethodException(typeof(HashSet<ObjectIndicatorSource>.Enumerator).FullName, "get_Current");

    private static readonly MethodInfo HashSetEnumMoveNext =
        AccessTools.Method(typeof(HashSet<ObjectIndicatorSource>.Enumerator), nameof(HashSet<ObjectIndicatorSource>.Enumerator.MoveNext), Type.EmptyTypes)
        ?? throw new MissingMethodException(typeof(HashSet<ObjectIndicatorSource>.Enumerator).FullName, nameof(HashSet<ObjectIndicatorSource>.Enumerator.MoveNext));

    private static readonly MethodInfo SeenDictGetCount =
        AccessTools.PropertyGetter(typeof(Dictionary<ObjectIndicatorSource, Time>), nameof(Dictionary<ObjectIndicatorSource, Time>.Count))
        ?? throw new MissingMethodException(typeof(Dictionary<ObjectIndicatorSource, Time>).FullName, "get_Count");

    private static readonly MethodInfo FormatIndicatorDistanceMethod =
        AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(FormatIndicatorDistance))
        ?? throw new MissingMethodException(nameof(LargeMapHudOptimizations), nameof(FormatIndicatorDistance));

    private static readonly MethodInfo ExpireMissionCachesImplMethod =
        AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(ExpireMissionAssociationCachesImpl))
        ?? throw new MissingMethodException(nameof(LargeMapHudOptimizations), nameof(ExpireMissionAssociationCachesImpl));

    private static readonly MethodInfo OnAssociationCachesClearedMethod =
        AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(OnAssociationCachesCleared))
        ?? throw new MissingMethodException(nameof(LargeMapHudOptimizations), nameof(OnAssociationCachesCleared));

    private static readonly MethodInfo OnAssociationCacheWriteMethod =
        AccessTools.Method(typeof(LargeMapHudOptimizations), nameof(OnAssociationCacheWrite))
        ?? throw new MissingMethodException(nameof(LargeMapHudOptimizations), nameof(OnAssociationCacheWrite));

    internal sealed class DistanceTextCacheEntry
    {
        public bool HasValue;
        public int DistanceBits;
        public int LanguageGeneration;
        public CultureInfo? Culture;
        public string? Format;
        public string? Language;
        public string Text = "";
    }

    internal sealed class MissionCacheExpiryState
    {
        /// <summary>
        /// Guaranteed lower bound on <c>LastGetTime.Seconds</c> across all entries currently in the three association
        /// caches (<see cref="double.PositiveInfinity"/> when empty, <see cref="double.NegativeInfinity"/> when
        /// uncalibrated).
        /// </summary>
        public double EarliestLastGetSeconds = double.PositiveInfinity;

        /// <summary>
        /// Expected sum of the three association dictionary counts; mismatch forces a full recalibrating scan.
        /// </summary>
        public int TrackedCount;

        /// <summary>Number of full dictionary expiry scans executed (for test verification; incremented only on slow path).</summary>
        internal int ScanCount;
    }

    private static readonly ConditionalWeakTable<ObjectIndicator, DistanceTextCacheEntry> DistanceCache = new();
    private static readonly ConditionalWeakTable<MissionManager, MissionCacheExpiryState> MissionExpiryStates = new();
    private static readonly object LifecycleLock = new();
    private static bool _subscribed;
    private static int _languageGeneration;

    internal static void Initialize()
    {
        lock (LifecycleLock)
        {
            if (!_subscribed)
            {
                Strings.LanguageLoaded += OnLanguageLoaded;
                _subscribed = true;
            }
        }
    }

    internal static void Disable()
    {
        lock (LifecycleLock)
        {
            if (_subscribed)
            {
                Strings.LanguageLoaded -= OnLanguageLoaded;
                _subscribed = false;
            }
        }
        Interlocked.Increment(ref _languageGeneration);
        DistanceCache.Clear();
        MissionExpiryStates.Clear();
    }

    private static void OnLanguageLoaded(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _languageGeneration);
        DistanceCache.Clear();
    }

    private static MethodInfo Require(Type type, string name, Type[]? paramTypes = null) =>
        (paramTypes == null ? type.GetMethod(name, All) : type.GetMethod(name, All, null, paramTypes, null))
        ?? throw new MissingMethodException(type.FullName, name);

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original, ILGenerator generator)
    {
        (MethodInfo target, string sha) = Targets.Single(t => t.Target == original);
        List<CodeInstruction> code = Patcher.RequireIl(instructions, sha, target.DeclaringType!.Name + "." + target.Name);

        if (target == MinimapOnUpdateMinimap)
        {
            return PatchMinimapOnUpdateMinimap(code, generator);
        }
        if (target == GameGuiUpdateIndicators)
        {
            return PatchGameGuiUpdateIndicators(code, generator);
        }
        if (target == ObjectIndicatorUpdate)
        {
            return PatchObjectIndicatorUpdate(code);
        }
        if (target == MissionExpireCaches)
        {
            return PatchMissionExpireCaches(code);
        }
        if (target == MissionClearCaches)
        {
            return PatchMissionClearCaches(code);
        }
        if (target == MissionGetShipAssociation || target == MissionGetPoiAssociation || target == MissionGetNodeAssociation)
        {
            return PatchMissionGetAssociation(code, generator);
        }

        throw new InvalidOperationException("unexpected LargeMapHudOptimizations target: " + target);
    }

    /// <summary>
    /// Replaces <c>tempList2</c> (<c>TempList&lt;ObjectIndicatorSource&gt;</c>) in <c>Minimap.OnUpdateMinimap</c>
    /// with <c>TempHashSet&lt;ObjectIndicatorSource&gt;</c> so stale-widget removal is <c>O(M)</c> instead of
    /// <c>O(M²)</c>, keeping the exact <c>using</c> / <c>try-finally</c> structure and update order.
    /// </summary>
    private static List<CodeInstruction> PatchMinimapOnUpdateMinimap(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape:
        // [13] call TempList<ObjectIndicatorSource>.Alloc(IEnumerable<...>)
        // [14] stloc.1
        // [44] ldloc.1, [45] ldloc.s V_4, [46] callvirt List<...>.Remove
        // [56] L3: ldloc.1, [57] callvirt List<...>.GetEnumerator, [58] stloc.s V_6
        // [60] L5: ldloca.s V_6, [61] call List<...>.Enumerator.get_Current
        // [78] L4: ldloca.s V_6, [79] call List<...>.Enumerator.MoveNext
        // [82] ldloca.s V_6 [BeginFinallyBlock], [83] constrained. List<...>.Enumerator
        // [182] ldloc.1 [BeginFinallyBlock], [184] ldloc.1, [185] callvirt Dispose
        if (code[13].opcode != OpCodes.Call
            || code[13].operand is not MethodInfo { Name: nameof(TempList<ObjectIndicatorSource>.Alloc) } allocMethod
            || allocMethod.DeclaringType != typeof(TempList<ObjectIndicatorSource>)
            || code[14].opcode != OpCodes.Stloc_1
            || code[44].opcode != OpCodes.Ldloc_1
            || code[46].opcode != OpCodes.Callvirt
            || code[46].operand is not MethodInfo { Name: nameof(List<ObjectIndicatorSource>.Remove) }
            || code[56].opcode != OpCodes.Ldloc_1
            || code[57].opcode != OpCodes.Callvirt
            || code[57].operand is not MethodInfo { Name: nameof(List<ObjectIndicatorSource>.GetEnumerator) }
            || code[58].opcode != OpCodes.Stloc_S
            || code[60].opcode != OpCodes.Ldloca_S
            || code[61].opcode != OpCodes.Call
            || code[78].opcode != OpCodes.Ldloca_S
            || code[79].opcode != OpCodes.Call
            || code[82].opcode != OpCodes.Ldloca_S
            || code[83].opcode != OpCodes.Constrained
            || code[182].opcode != OpCodes.Ldloc_1
            || code[184].opcode != OpCodes.Ldloc_1
            || code[185].opcode != OpCodes.Callvirt
            || code[185].operand is not MethodInfo { Name: nameof(IDisposable.Dispose) })
        {
            throw new InvalidOperationException("Minimap.OnUpdateMinimap: unexpected IL shape");
        }

        LocalBuilder tempSet = generator.DeclareLocal(typeof(TempHashSet<ObjectIndicatorSource>));
        LocalBuilder setEnum = generator.DeclareLocal(typeof(HashSet<ObjectIndicatorSource>.Enumerator));

        code[13].operand = AllocMinimapKeySet;
        code[14].opcode = OpCodes.Stloc;
        code[14].operand = tempSet;

        code[44].opcode = OpCodes.Ldloc;
        code[44].operand = tempSet;
        code[46].operand = HashSetRemove;

        code[56].opcode = OpCodes.Ldloc;
        code[56].operand = tempSet;
        code[57].operand = HashSetGetEnumerator;
        code[58].opcode = OpCodes.Stloc;
        code[58].operand = setEnum;

        code[60].opcode = OpCodes.Ldloca;
        code[60].operand = setEnum;
        code[61].operand = HashSetEnumCurrent;

        code[78].opcode = OpCodes.Ldloca;
        code[78].operand = setEnum;
        code[79].operand = HashSetEnumMoveNext;

        code[82].opcode = OpCodes.Ldloca;
        code[82].operand = setEnum;
        code[83].operand = typeof(HashSet<ObjectIndicatorSource>.Enumerator);

        code[182].opcode = OpCodes.Ldloc;
        code[182].operand = tempSet;
        code[184].opcode = OpCodes.Ldloc;
        code[184].operand = tempSet;
        code[185].operand = TempHashSetDispose;

        return code;
    }

    /// <summary>
    /// Allocates a pooled <see cref="TempHashSet{T}"/> populated from <paramref name="keys"/> using
    /// <see cref="Dictionary{TKey, TValue}.KeyCollection.Enumerator"/> directly to avoid boxing the struct enumerator.
    /// </summary>
    internal static TempHashSet<ObjectIndicatorSource> AllocKeySet<TValue>(
        Dictionary<ObjectIndicatorSource, TValue>.KeyCollection keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        TempHashSet<ObjectIndicatorSource> set = TempHashSet<ObjectIndicatorSource>.Alloc();
        foreach (ObjectIndicatorSource key in keys)
        {
            set.Add(key);
        }
        return set;
    }

    /// <summary>
    /// Guards <c>_alreadySeenIndicators.RemoveAll(...)</c> in <c>GameGui.UpdateIndicators</c> with
    /// <c>if (_alreadySeenIndicators.Count &gt; 0)</c> so idle frames skip delegate creation and scanning.
    /// </summary>
    private static List<CodeInstruction> PatchGameGuiUpdateIndicators(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape:
        // [212] L26: ldarg.0
        // [213] ldfld _alreadySeenIndicators
        // [214] ldarg.0
        // [215] ldftn <UpdateIndicators>b__149_0
        // [216] newobj Predicate<KeyValuePair<ObjectIndicatorSource, Time>>..ctor
        // [217] call Algorithms.RemoveAll<KeyValuePair<ObjectIndicatorSource, Time>>
        // [218] pop
        // [219] ldloc.0
        if (code[212].opcode != OpCodes.Ldarg_0
            || code[213].opcode != OpCodes.Ldfld
            || code[213].operand is not FieldInfo { Name: "_alreadySeenIndicators" } seenField
            || code[216].opcode != OpCodes.Newobj
            || code[217].opcode != OpCodes.Call
            || code[217].operand is not MethodInfo { Name: "RemoveAll" }
            || code[218].opcode != OpCodes.Pop
            || code[219].opcode != OpCodes.Ldloc_0)
        {
            throw new InvalidOperationException("GameGui.UpdateIndicators: unexpected IL shape");
        }

        Label skipRemoveAll = generator.DefineLabel();
        code[219].labels.Add(skipRemoveAll);

        CodeInstruction loadThis = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[212]);
        code.InsertRange(212,
        [
            loadThis,
            new CodeInstruction(OpCodes.Ldfld, seenField),
            new CodeInstruction(OpCodes.Callvirt, SeenDictGetCount),
            new CodeInstruction(OpCodes.Brfalse, skipRemoveAll),
        ]);
        return code;
    }

    /// <summary>
    /// Replaces <c>Strings.FormatText("Hud/IndicatorDistFmt", num2)</c> in <c>ObjectIndicator.Update</c> with
    /// <see cref="FormatIndicatorDistance"/>, keeping text clearing and color updates untouched.
    /// </summary>
    private static List<CodeInstruction> PatchObjectIndicatorUpdate(List<CodeInstruction> code)
    {
        // Pinned shape:
        // [131] ldstr "Hud/IndicatorDistFmt"
        // [132] ldc.i4.1, [133] newarr System.Object, [134] dup, [135] ldc.i4.0,
        // [136] ldloc.s V_13 (Single), [137] box Single, [138] stelem.ref
        // [139] call String Strings.FormatText(String, Object[])
        // [140] callvirt Void set_Text(String)
        if (code[131].opcode != OpCodes.Ldstr
            || code[131].operand is not string fmtKey
            || fmtKey != "Hud/IndicatorDistFmt"
            || code[133].opcode != OpCodes.Newarr
            || code[136].opcode != OpCodes.Ldloc_S
            || code[136].operand is not { } distLocal
            || code[137].opcode != OpCodes.Box
            || code[139].opcode != OpCodes.Call
            || code[139].operand is not MethodInfo { Name: nameof(Strings.FormatText) }
            || code[140].opcode != OpCodes.Callvirt
            || code[140].operand is not MethodInfo { Name: "set_Text" })
        {
            throw new InvalidOperationException("ObjectIndicator.Update: unexpected IL shape");
        }

        for (int i = 131; i <= 139; i++)
        {
            if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
            {
                throw new InvalidOperationException("ObjectIndicator.Update: unexpected label or block in distance format sequence");
            }
        }

        code.RemoveRange(131, 9);
        code.InsertRange(131,
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldstr, fmtKey),
            new CodeInstruction(OpCodes.Ldloc_S, distLocal),
            new CodeInstruction(OpCodes.Call, FormatIndicatorDistanceMethod),
        ]);
        return code;
    }

    /// <summary>
    /// Formats an off-screen indicator distance using the same <c>Strings.GetText</c> + <c>string.Format</c> error
    /// semantics as <c>Strings.FormatText</c>, cached per <see cref="ObjectIndicator"/> by exact float bits, resolved
    /// format string, <see cref="CultureInfo.CurrentCulture"/>, and <c>Strings</c> language / reload generation.
    /// </summary>
    internal static string FormatIndicatorDistance(ObjectIndicator indicator, string key, float distanceKm)
    {
        string format = Strings.GetText(key);
        int distBits = BitConverter.SingleToInt32Bits(distanceKm);
        CultureInfo culture = CultureInfo.CurrentCulture;
        string? language = Strings.s_curLang;
        int languageGen = Volatile.Read(ref _languageGeneration);

        DistanceTextCacheEntry entry = DistanceCache.GetOrCreateValue(indicator);
        if (entry.HasValue
            && entry.DistanceBits == distBits
            && entry.LanguageGeneration == languageGen
            && ReferenceEquals(entry.Culture, culture)
            && string.Equals(entry.Format, format, StringComparison.Ordinal)
            && string.Equals(entry.Language, language, StringComparison.Ordinal))
        {
            return entry.Text;
        }

        string formatted;
        try
        {
            formatted = string.Format(culture, format, distanceKm);
        }
        catch (Exception)
        {
            formatted = format;
        }

        entry.HasValue = true;
        entry.DistanceBits = distBits;
        entry.LanguageGeneration = languageGen;
        entry.Culture = culture;
        entry.Format = format;
        entry.Language = language;
        entry.Text = formatted;
        return formatted;
    }

    /// <summary>Pins <c>ExpireMissionAssociationCache&lt;MetaShip&gt;</c> and routes <c>ExpireMissionAssociationCaches</c> to the earliest-expiry fast path.</summary>
    private static List<CodeInstruction> PatchMissionExpireCaches(List<CodeInstruction> code)
    {
        if (code[3].operand is not MethodInfo { Name: "ExpireMissionAssociationCache" } expireGeneric)
        {
            throw new InvalidOperationException("MissionManager.ExpireMissionAssociationCaches: missing ExpireMissionAssociationCache call");
        }
        _ = Patcher.RequireIl(
            PatchProcessor.GetOriginalInstructions(expireGeneric),
            MissionExpireCacheGenericIlSha256,
            "MissionManager.ExpireMissionAssociationCache");

        return
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, ExpireMissionCachesImplMethod),
            new CodeInstruction(OpCodes.Ret),
        ];
    }

    /// <summary>Notifies the expiry tracker after <c>MissionManager.ClearAssociateCaches</c> clears all three caches.</summary>
    private static List<CodeInstruction> PatchMissionClearCaches(List<CodeInstruction> code)
    {
        if (code[^1].opcode != OpCodes.Ret)
        {
            throw new InvalidOperationException("MissionManager.ClearAssociateCaches: expected trailing ret");
        }
        code.InsertRange(code.Count - 1,
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Call, OnAssociationCachesClearedMethod),
        ]);
        return code;
    }

    /// <summary>Notifies the expiry tracker on both the cache-hit update and cache-miss insert of <c>GetMissionAssociation</c>.</summary>
    private static List<CodeInstruction> PatchMissionGetAssociation(List<CodeInstruction> code, ILGenerator generator)
    {
        // Pinned shape (identical for MetaShip, POIDoodad, MapNode):
        // HIT:  [6] ldloca.s V_0, [7] call get_Clock, [8] callvirt get_Time, [9] stfld Item3,
        //       [10..14] cache[key] = value, [15] ldarg.2 ...
        // MISS: [72] call get_Clock, [73] callvirt get_Time, [74] newobj ValueTuple..ctor,
        //       [75] callvirt set_Item, [76] ldloc.1, [77] ret.
        if (code[6].opcode != OpCodes.Ldloca_S
            || code[6].operand is not { } tupleLocal
            || code[9].opcode != OpCodes.Stfld
            || code[9].operand is not FieldInfo { Name: "Item3" } item3Field
            || code[14].opcode != OpCodes.Callvirt
            || code[14].operand is not MethodInfo { Name: "set_Item" }
            || code[73].opcode != OpCodes.Callvirt
            || code[73].operand is not MethodInfo { Name: "get_Time" }
            || code[75].opcode != OpCodes.Callvirt
            || code[75].operand is not MethodInfo { Name: "set_Item" })
        {
            throw new InvalidOperationException("MissionManager.GetMissionAssociation: unexpected IL shape");
        }

        LocalBuilder writtenTime = generator.DeclareLocal(typeof(Time));

        // Insert back-to-front so earlier indices stay valid.
        code.InsertRange(76,
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldloc, writtenTime),
            new CodeInstruction(OpCodes.Ldc_I4_1),
            new CodeInstruction(OpCodes.Call, OnAssociationCacheWriteMethod),
        ]);

        code.InsertRange(74,
        [
            new CodeInstruction(OpCodes.Dup),
            new CodeInstruction(OpCodes.Stloc, writtenTime),
        ]);

        code.InsertRange(15,
        [
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldloca_S, tupleLocal),
            new CodeInstruction(OpCodes.Ldfld, item3Field),
            new CodeInstruction(OpCodes.Ldc_I4_0),
            new CodeInstruction(OpCodes.Call, OnAssociationCacheWriteMethod),
        ]);

        return code;
    }

    internal static MissionCacheExpiryState? TryGetMissionExpiryState(MissionManager manager) =>
        MissionExpiryStates.TryGetValue(manager, out MissionCacheExpiryState? state) ? state : null;

    internal static void OnAssociationCachesCleared(MissionManager manager)
    {
        if (MissionExpiryStates.TryGetValue(manager, out MissionCacheExpiryState? state))
        {
            state.EarliestLastGetSeconds = double.PositiveInfinity;
            state.TrackedCount = 0;
        }
    }

    internal static void OnAssociationCacheWrite(MissionManager manager, Time writtenTime, bool isInsert)
    {
        MissionCacheExpiryState state = MissionExpiryStates.GetOrCreateValue(manager);
        int totalCount = manager._shipAssociationCache.Count
            + manager._poiAssociationCache.Count
            + manager._nodeAssociationCache.Count;

        if (state.TrackedCount < 0)
        {
            return;
        }

        int expectedCount = isInsert ? state.TrackedCount + 1 : state.TrackedCount;
        if (totalCount != expectedCount)
        {
            // Untracked external mutation detected: force a recalibrating scan on next expiry check.
            state.EarliestLastGetSeconds = double.NegativeInfinity;
            state.TrackedCount = -1;
            return;
        }

        state.TrackedCount = totalCount;
        double secs = writtenTime.Seconds;
        if (double.IsNaN(secs))
        {
            state.EarliestLastGetSeconds = double.NegativeInfinity;
        }
        else if (secs < state.EarliestLastGetSeconds)
        {
            state.EarliestLastGetSeconds = secs;
        }
    }

    internal static void ExpireMissionAssociationCachesImpl(MissionManager manager)
    {
        var ships = manager._shipAssociationCache;
        var pois = manager._poiAssociationCache;
        var nodes = manager._nodeAssociationCache;
        int totalCount = ships.Count + pois.Count + nodes.Count;
        if (totalCount == 0)
        {
            if (MissionExpiryStates.TryGetValue(manager, out MissionCacheExpiryState? emptyState))
            {
                emptyState.EarliestLastGetSeconds = double.PositiveInfinity;
                emptyState.TrackedCount = 0;
            }
            return;
        }

        Time cutoff = App.Clock.Time - 10f;
        MissionCacheExpiryState state = MissionExpiryStates.GetOrCreateValue(manager);
        if (state.TrackedCount == totalCount && state.EarliestLastGetSeconds >= cutoff.Seconds)
        {
            return;
        }

        state.ScanCount++;
        double earliest = double.PositiveInfinity;
        if (ships.Count > 0)
        {
            earliest = ExpireCacheAndTrackEarliest(ships, cutoff, earliest);
        }
        if (pois.Count > 0)
        {
            earliest = ExpireCacheAndTrackEarliest(pois, cutoff, earliest);
        }
        if (nodes.Count > 0)
        {
            earliest = ExpireCacheAndTrackEarliest(nodes, cutoff, earliest);
        }

        state.EarliestLastGetSeconds = earliest;
        state.TrackedCount = ships.Count + pois.Count + nodes.Count;
    }

    private static double ExpireCacheAndTrackEarliest<TKey>(
        Dictionary<TKey, (Mission? Mission, MissionAssociation Association, Time LastGetTime)> cache,
        Time cutoff,
        double earliest) where TKey : notnull
    {
        TempList<TKey>? expired = null;
        try
        {
            foreach (KeyValuePair<TKey, (Mission? Mission, MissionAssociation Association, Time LastGetTime)> pair in cache)
            {
                Time lastGetTime = pair.Value.LastGetTime;
                if (lastGetTime < cutoff)
                {
                    expired ??= TempList<TKey>.Alloc();
                    expired.Add(pair.Key);
                }
                else
                {
                    double secs = lastGetTime.Seconds;
                    if (double.IsNaN(secs))
                    {
                        earliest = double.NegativeInfinity;
                    }
                    else if (secs < earliest)
                    {
                        earliest = secs;
                    }
                }
            }

            if (expired != null)
            {
                foreach (TKey key in expired)
                {
                    cache.Remove(key);
                }
            }
        }
        finally
        {
            expired?.Dispose();
        }
        return earliest;
    }
}
