using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Networks;
using Cosmoteer.Ships.Networks.Queries;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Graphics;
using Cosmoteer.Ships.Parts.Logic;
using Halfling;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// During client render smoothing (<c>PartSmoothedValue.SmoothedValueManager.Update</c>, never <c>FixedUpdate</c>),
/// <c>R</c> moving radiators on a thermal subnetwork each notify the subnetwork's
/// <see cref="SubnetworkValueQueryResult{TPart, TComponent}"/>, which fans out <c>ValueChanged</c> to all <c>P</c>
/// downstream thermal-glow pipes/exchangers <c>R</c> times (<c>O(R*P)</c>) even though every quad color update is
/// deferred until <c>BeforeDraw</c>.
/// <para/>
/// While inside <c>SmoothedValueManager.Update</c> (entered/exited via <see cref="SmoothedActiveSet"/>'s single
/// chokepoint), every <c>UpdateDataFor</c> call and parent subnetwork propagation still runs immediately in exact
/// vanilla order (100% bit-identical float accumulation; <c>_cache.ResourceOperationOngoing</c> is never touched).
/// Only the <c>ValueChanged</c> fan-out of audited <b>terminal</b> <c>SubnetworkValueQueryResult&lt;Part, PartComponent&gt;</c>
/// instances whose subscribers are exclusively <see cref="PartNetworkValueReceiver"/> -&gt; <see cref="PartValueColor"/>
/// -&gt; <see cref="PartGraphics"/> / <see cref="PartToggledBlendSprites"/> on the same ship is deferred and flushed
/// once in first-touch order at scope exit, reducing thermal notification fan-out from <c>O(R*P)</c> to <c>O(P)</c>
/// (with cached <c>ReferenceEquals</c> checks per radiator). Any unknown subscriber, nested query, re-entrant update,
/// foreign Harmony patch, inactive <see cref="ColorUpdateStayRegistered"/>, or non-live instantiation falls back to
/// immediate vanilla invocation.
/// Strictly zero visual loss; render-only. Off: <c>UNOFFICIAL_PATCH_THERMAL_COALESCE=0</c>.
/// </summary>
internal static class ThermalValueCoalesce
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_THERMAL_COALESCE"))
        && ColorUpdateStayRegistered.Requested;
    internal static bool IsRequested(string? value) => value != "0";
    internal static bool IsRequested(string? thermalValue, string? stayRegisteredValue) =>
        IsRequested(thermalValue) && ColorUpdateStayRegistered.IsRequested(stayRegisteredValue);

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private const string OnValueChangedIlSha256 = "5B552DAEECCBE494A93D5F16390A28DFBE532FA6511FEDE3C79BEF8EFA323BF2";
    private const string DependenciesIlSha256 = "B87F89FC1EF7A964629EA27960C74D2528B0E5523403F781AC3DB6F7807D1C89";

    internal static readonly MethodInfo Target = typeof(SubnetworkValueQueryResult<Part, PartComponent>).GetMethod("OnValueChanged", All)
        ?? throw new MissingMethodException(nameof(SubnetworkValueQueryResult<Part, PartComponent>), "OnValueChanged");

    private static readonly MethodInfo UpdateDataForMethod = typeof(SubnetworkValueQueryResult<Part, PartComponent>).GetMethod("UpdateDataFor", All)
        ?? throw new MissingMethodException(nameof(SubnetworkValueQueryResult<Part, PartComponent>), "UpdateDataFor");

    private static readonly MethodInfo ReceiverOnSubnetworkValueChangedMethod = typeof(PartNetworkValueReceiver).GetMethod("OnSubnetworkValueChanged", All)
        ?? throw new MissingMethodException(nameof(PartNetworkValueReceiver), "OnSubnetworkValueChanged");

    private static readonly MethodInfo ReceiverSetValueMethod = AccessTools.PropertySetter(typeof(PartNetworkValueReceiver), nameof(PartNetworkValueReceiver.Value))
        ?? throw new MissingMethodException(nameof(PartNetworkValueReceiver), "set_Value");

    private static readonly MethodInfo ValueColorOnValueChangedMethod = typeof(PartValueColor).GetMethod("OnValueChanged", All)
        ?? throw new MissingMethodException(nameof(PartValueColor), "OnValueChanged");

    private static readonly MethodInfo PartGraphicsOnColorChangedMethod = typeof(PartGraphics).GetMethod("OnColorChanged", All)
        ?? throw new MissingMethodException(nameof(PartGraphics), "OnColorChanged");

    private static readonly MethodInfo PartToggledBlendSpritesOnColorChangedMethod = typeof(PartToggledBlendSprites).GetMethod("OnColorChanged", All)
        ?? throw new MissingMethodException(nameof(PartToggledBlendSprites), "OnColorChanged");

    private static readonly MethodInfo EventInvokeMethod = AccessTools.Method(typeof(EventHandler<EventArgs>), nameof(EventHandler<EventArgs>.Invoke))
        ?? throw new MissingMethodException(nameof(EventHandler<EventArgs>), nameof(EventHandler<EventArgs>.Invoke));

    private static readonly MethodInfo DispatchValueChangedMethod = typeof(ThermalValueCoalesce).GetMethod(nameof(DispatchValueChanged), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new MissingMethodException(nameof(ThermalValueCoalesce), nameof(DispatchValueChanged));

    private static readonly AccessTools.FieldRef<SubnetworkValueQueryResult<Part, PartComponent>, EventHandler<EventArgs>?> QueryValueChanged =
        AccessTools.FieldRefAccess<SubnetworkValueQueryResult<Part, PartComponent>, EventHandler<EventArgs>?>("ValueChanged");

    private static readonly AccessTools.FieldRef<PartNetworkValueReceiver, EventHandler<EventArgs>?> ReceiverValueChanged =
        AccessTools.FieldRefAccess<PartNetworkValueReceiver, EventHandler<EventArgs>?>("ValueChanged");

    private static readonly AccessTools.FieldRef<PartNetworkValueReceiver, float> ReceiverValueField =
        AccessTools.FieldRefAccess<PartNetworkValueReceiver, float>("<Value>k__BackingField");

    private static readonly AccessTools.FieldRef<PartValueColor, EventHandler<EventArgs>?> ColorChanged =
        AccessTools.FieldRefAccess<PartValueColor, EventHandler<EventArgs>?>("ColorChanged");

    internal static readonly MethodBase[] Dependencies =
    [
        Target,
        UpdateDataForMethod,
        SmoothedActiveSet.Target,
        ReceiverOnSubnetworkValueChangedMethod,
        ReceiverSetValueMethod,
        ValueColorOnValueChangedMethod,
        PartGraphicsOnColorChangedMethod,
        PartToggledBlendSpritesOnColorChangedMethod,
    ];

    internal static (MethodBase Target, Type Patch)[] Patches => Requested ? [(Target, typeof(ThermalValueCoalesce))] : [];

    internal enum ScopeToken : byte
    {
        None,
        Outer,
        Reentrant,
    }

    private sealed class AuditEntry(
        SubnetworkValueQueryResult<Part, PartComponent> query,
        Ship ship,
        EventHandler<EventArgs> queryHandler,
        PartNetworkValueReceiver[] receivers,
        EventHandler<EventArgs>[] receiverHandlers,
        PartValueColor[] colors,
        EventHandler<EventArgs>[] colorHandlers)
    {
        public readonly SubnetworkValueQueryResult<Part, PartComponent> Query = query;
        public readonly Ship Ship = ship;
        public readonly EventHandler<EventArgs> QueryHandler = queryHandler;
        public readonly PartNetworkValueReceiver[] Receivers = receivers;
        public readonly EventHandler<EventArgs>[] ReceiverHandlers = receiverHandlers;
        public readonly PartValueColor[] Colors = colors;
        public readonly EventHandler<EventArgs>[] ColorHandlers = colorHandlers;
    }

    private sealed class ScopeState
    {
        public Ship? Ship;
        public int Depth;
        public bool Flushing;
        public readonly List<SubnetworkValueQueryResult<Part, PartComponent>> Order = [];
        public readonly Dictionary<SubnetworkValueQueryResult<Part, PartComponent>, AuditEntry> Deferred = new(ReferenceEqualityComparer.Instance);
        public readonly HashSet<SubnetworkValueQueryResult<Part, PartComponent>> Rejected = new(ReferenceEqualityComparer.Instance);
    }

    // Keyed by the immutable query ValueChanged delegate so detached receivers are dropped once ValueChanged mutates.
    private static readonly ConditionalWeakTable<EventHandler<EventArgs>, AuditEntry> AuditCache = new();
    private static long _auditCalls;

    [ThreadStatic] private static ScopeState? _scope;
    private static int _ready;
    private static string? _foreign, _loggedForeign;
    private static HashSet<(Module, int)>? _dependencySet;

    internal static long AuditCallCount => Volatile.Read(ref _auditCalls);
    internal static bool Ready => Volatile.Read(ref _ready) != 0;
    internal static bool Active => Ready && Volatile.Read(ref _foreign) == null && ColorUpdateStayRegistered.Active;

    /// <summary>Replaces only <c>ValueChanged.Invoke(this, EventArgs.Empty)</c> inside <c>SubnetworkValueQueryResult.OnValueChanged</c>.</summary>
    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        ValidateNative();
        List<CodeInstruction> code = Patcher.RequireIl(instructions, OnValueChangedIlSha256, "SubnetworkValueQueryResult.OnValueChanged");
        int replaced = 0;
        foreach (CodeInstruction ci in code)
        {
            if (ci.opcode == OpCodes.Callvirt && Equals(ci.operand, EventInvokeMethod))
            {
                ci.opcode = OpCodes.Call;
                ci.operand = DispatchValueChangedMethod;
                replaced++;
            }
        }
        if (replaced != 1) throw new InvalidOperationException($"SubnetworkValueQueryResult.OnValueChanged: expected 1 ValueChanged.Invoke call, found {replaced}");
        return code;
    }

    internal static void ValidateNative()
    {
        _ = Patcher.RequireIl(Dependencies.SelectMany(m => PatchProcessor.GetOriginalInstructions(m)), DependenciesIlSha256, "ThermalValueCoalesce dependencies");
    }

    /// <summary>Throws when the game changed or a required hook is missing; stays inactive if ColorUpdateStayRegistered or shared-generic retarget is unavailable.</summary>
    internal static bool Initialize(bool retargetAvailable)
    {
        if (!Requested) return true;
        if (!ColorUpdateStayRegistered.Ready)
        {
            Log.Info("Thermal glow fan-out coalescing inactive: ColorUpdateStayRegistered unavailable");
            return false;
        }
        if (!retargetAvailable)
        {
            Log.Info("Thermal glow fan-out coalescing inactive: shared generic retarget unavailable");
            return false;
        }
        return InitializeInstalled();
    }

    internal static bool InitializeInstalled()
    {
        ValidateNative();
        Patches? onValuePatches = Harmony.GetPatchInfo(Target);
        if (onValuePatches == null || !onValuePatches.Transpilers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(ThermalValueCoalesce)))
            throw new InvalidOperationException("ThermalValueCoalesce hook missing on SubnetworkValueQueryResult.OnValueChanged");
        Patches? updatePatches = Harmony.GetPatchInfo(SmoothedActiveSet.Target);
        if (updatePatches == null
            || !updatePatches.Prefixes.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(SmoothedActiveSet))
            || !updatePatches.Finalizers.Any(p => p.owner == Patcher.HarmonyId && p.PatchMethod.DeclaringType == typeof(SmoothedActiveSet)))
            throw new InvalidOperationException("ThermalValueCoalesce scope hook missing on SmoothedValueManager.Update");
        _dependencySet = Dependencies.Select(m => (m.Module, m.MetadataToken)).ToHashSet();
        SetForeign(ScanForeign());
        Volatile.Write(ref _ready, 1);
        Log.Info("Thermal glow fan-out coalescing ready");
        return true;
    }

    internal static bool IsDependency(MethodBase method) => _dependencySet != null && _dependencySet.Contains((method.Module, method.MetadataToken));

    internal static void SetForeign(string? reason)
    {
        Volatile.Write(ref _foreign, reason);
        if (reason != null && Interlocked.Exchange(ref _loggedForeign, reason) == null)
            Log.Info("Thermal glow fan-out coalescing paused (vanilla fan-out): " + reason);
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
        ScopeState? scope = _scope;
        if (scope == null) return;
        scope.Depth = 0;
        scope.Ship = null;
        scope.Flushing = false;
        scope.Order.Clear();
        scope.Deferred.Clear();
        scope.Rejected.Clear();
    }

    /// <summary>Opens the per-thread, per-manager coalescing scope for <c>SmoothedValueManager.Update</c>.</summary>
    internal static ScopeToken Enter(PartSmoothedValue.SmoothedValueManager manager)
    {
        if (!Active) return ScopeToken.None;
        ScopeState scope = _scope ??= new ScopeState();
        if (scope.Depth > 0 || scope.Flushing)
        {
            scope.Depth++;
            return ScopeToken.Reentrant;
        }
        scope.Ship = manager.Ship;
        scope.Depth = 1;
        return ScopeToken.Outer;
    }

    /// <summary>Closes the scope and flushes deferred terminal query notifications in first-touch order.</summary>
    internal static void Exit(ScopeToken token)
    {
        if (token == ScopeToken.None) return;
        ScopeState? scope = _scope;
        if (scope == null) return;
        if (token == ScopeToken.Reentrant)
        {
            if (scope.Depth > 0) scope.Depth--;
            return;
        }
        Ship? scopeShip = scope.Ship;
        scope.Depth = 0;
        scope.Ship = null;
        scope.Rejected.Clear();
        if (scope.Order.Count == 0)
        {
            scope.Deferred.Clear();
            return;
        }
        scope.Flushing = true;
        try
        {
            for (int i = 0; i < scope.Order.Count; i++)
            {
                SubnetworkValueQueryResult<Part, PartComponent> query = scope.Order[i];
                if (!scope.Deferred.Remove(query, out AuditEntry? entry)) continue;
                EventHandler<EventArgs>? currentHandler = QueryValueChanged(query);
                if (currentHandler == null) continue;
                if (scopeShip != null && IsEntryValid(entry, query, scopeShip, currentHandler))
                    currentHandler.Invoke(query, EventArgs.Empty);
                else
                    FlushSnapshotted(query, currentHandler, entry);
            }
        }
        finally
        {
            scope.Order.Clear();
            scope.Deferred.Clear();
            scope.Rejected.Clear();
            scope.Flushing = false;
        }
    }

    /// <summary>
    /// Slow fallback when subscriptions mutated after the last radiator deferred <paramref name="query"/>: mirrors
    /// vanilla <c>PartNetworkValueReceiver</c> -&gt; <c>PartValueColor</c> -&gt; visual updates while invoking only
    /// snapshotted listeners that remain subscribed (never newly added or detached listeners).
    /// </summary>
    private static void FlushSnapshotted(
        SubnetworkValueQueryResult<Part, PartComponent> query,
        EventHandler<EventArgs> currentQueryHandler,
        AuditEntry entry)
    {
        int rxIndex = 0;
        int colorIndex = 0;
        foreach (EventHandler<EventArgs> querySub in Delegate.EnumerateInvocationList(entry.QueryHandler))
        {
            PartNetworkValueReceiver rx = entry.Receivers[rxIndex];
            EventHandler<EventArgs> snapRxHandler = entry.ReceiverHandlers[rxIndex];
            rxIndex++;

            int rxColorStart = colorIndex;
            int rxColorCount = 0;
            foreach (EventHandler<EventArgs> _ in Delegate.EnumerateInvocationList(snapRxHandler))
                rxColorCount++;
            colorIndex += rxColorCount;

            if (!ContainsDelegate(currentQueryHandler, querySub) || !ReferenceEquals(rx._subnetworkValues, query))
                continue;

            EventHandler<EventArgs>? currentRxHandler = ReceiverValueChanged(rx);
            if (ReferenceEquals(currentRxHandler, snapRxHandler) && AreColorsUnchanged(entry, rxColorStart, rxColorCount))
            {
                querySub.Invoke(query, EventArgs.Empty);
                continue;
            }

            float next = ComputeReceiverValue(rx.Rules.Mode, query);
            ref float currentValue = ref ReceiverValueField(rx);
            if (next.Equals(currentValue)) continue;
            currentValue = next;

            if (currentRxHandler == null) continue;
            int c = rxColorStart;
            foreach (EventHandler<EventArgs> rxSub in Delegate.EnumerateInvocationList(snapRxHandler))
            {
                PartValueColor color = entry.Colors[c];
                EventHandler<EventArgs> snapColorHandler = entry.ColorHandlers[c];
                c++;
                if (!ContainsDelegate(currentRxHandler, rxSub)) continue;

                EventHandler<EventArgs>? currentColorHandler = ColorChanged(color);
                if (ReferenceEquals(currentColorHandler, snapColorHandler))
                {
                    rxSub.Invoke(rx, EventArgs.Empty);
                    continue;
                }

                color._needsRefresh = true;
                if (currentColorHandler == null) continue;
                foreach (EventHandler<EventArgs> colorSub in Delegate.EnumerateInvocationList(snapColorHandler))
                {
                    if (ContainsDelegate(currentColorHandler, colorSub))
                        colorSub.Invoke(color, EventArgs.Empty);
                }
            }
        }
    }

    private static bool ContainsDelegate(EventHandler<EventArgs> current, EventHandler<EventArgs> snap)
    {
        foreach (EventHandler<EventArgs> sub in Delegate.EnumerateInvocationList(current))
            if (sub.Equals(snap)) return true;
        return false;
    }

    private static bool AreColorsUnchanged(AuditEntry entry, int start, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!ReferenceEquals(ColorChanged(entry.Colors[start + i]), entry.ColorHandlers[start + i]))
                return false;
        }
        return true;
    }

    private static float ComputeReceiverValue(MultiValueMode mode, SubnetworkValueQueryResult<Part, PartComponent> query) => mode switch
    {
        MultiValueMode.Add => query.TotalValue,
        MultiValueMode.Multiply => MultiplyValues(query),
        MultiValueMode.Min => MinValues(query),
        MultiValueMode.Max => MaxValues(query),
        MultiValueMode.Average => query.TotalValue / query.ValueCount,
        _ => throw new InvalidEnumArgumentException("Mode"),
    };

    private static float MultiplyValues(SubnetworkValueQueryResult<Part, PartComponent> query)
    {
        float result = 1f;
        foreach (float value in query.Values) result *= value;
        return result;
    }

    private static float MinValues(SubnetworkValueQueryResult<Part, PartComponent> query)
    {
        float result = float.PositiveInfinity;
        foreach (float value in query.Values) result = Mathx.Min(result, value);
        return result;
    }

    private static float MaxValues(SubnetworkValueQueryResult<Part, PartComponent> query)
    {
        float result = float.NegativeInfinity;
        foreach (float value in query.Values) result = Mathx.Max(result, value);
        return result;
    }

    internal static void DispatchValueChanged(EventHandler<EventArgs> handler, object sender, EventArgs e)
    {
        if (TryDefer(sender, handler)) return;
        handler.Invoke(sender, e);
    }

    private static bool TryDefer(object queryObj, EventHandler<EventArgs> handler)
    {
        ScopeState? scope = _scope;
        if (scope == null || (scope.Depth == 0 && !scope.Flushing)) return false;
        if (queryObj is not SubnetworkValueQueryResult<Part, PartComponent> query) return false;
        if (scope.Depth != 1 || scope.Flushing || !Active)
        {
            scope.Deferred.Remove(query);
            return false;
        }
        Ship? scopeShip = scope.Ship;
        if (scopeShip == null)
        {
            scope.Deferred.Remove(query);
            return false;
        }
        if (scope.Deferred.TryGetValue(query, out AuditEntry? deferred))
        {
            if (IsEntryValid(deferred, query, scopeShip, handler))
                return true;
            AuditEntry? refreshed = GetOrAudit(query, handler, scopeShip);
            if (refreshed != null)
            {
                scope.Deferred[query] = refreshed;
                return true;
            }
            scope.Deferred.Remove(query);
            scope.Rejected.Add(query);
            return false;
        }
        if (scope.Rejected.Contains(query)) return false;
        AuditEntry? entry = GetOrAudit(query, handler, scopeShip);
        if (entry == null)
        {
            scope.Rejected.Add(query);
            return false;
        }
        scope.Deferred.Add(query, entry);
        scope.Order.Add(query);
        return true;
    }

    private static AuditEntry? GetOrAudit(
        SubnetworkValueQueryResult<Part, PartComponent> query,
        EventHandler<EventArgs> queryHandler,
        Ship scopeShip)
    {
        if (AuditCache.TryGetValue(queryHandler, out AuditEntry? cached) && IsEntryValid(cached, query, scopeShip, queryHandler))
            return cached;
        AuditEntry? audited = Audit(query, queryHandler, scopeShip);
        if (audited != null)
            AuditCache.AddOrUpdate(queryHandler, audited);
        else if (cached != null)
            AuditCache.Remove(queryHandler);
        return audited;
    }

    private static bool IsEntryValid(
        AuditEntry entry,
        SubnetworkValueQueryResult<Part, PartComponent> query,
        Ship scopeShip,
        EventHandler<EventArgs> queryHandler)
    {
        if (!ReferenceEquals(entry.Query, query)
            || !ReferenceEquals(entry.Ship, scopeShip)
            || !ReferenceEquals(entry.QueryHandler, queryHandler))
            return false;
        PartNetworkValueReceiver[] receivers = entry.Receivers;
        EventHandler<EventArgs>[] receiverHandlers = entry.ReceiverHandlers;
        for (int i = 0; i < receivers.Length; i++)
        {
            PartNetworkValueReceiver rx = receivers[i];
            if (!ReferenceEquals(rx._subnetworkValues, query)
                || !ReferenceEquals(rx.Ship, scopeShip)
                || !ReferenceEquals(ReceiverValueChanged(rx), receiverHandlers[i]))
                return false;
        }
        PartValueColor[] colors = entry.Colors;
        EventHandler<EventArgs>[] colorHandlers = entry.ColorHandlers;
        for (int j = 0; j < colors.Length; j++)
        {
            if (!ReferenceEquals(ColorChanged(colors[j]), colorHandlers[j]))
                return false;
        }
        return true;
    }

    private static AuditEntry? Audit(
        SubnetworkValueQueryResult<Part, PartComponent> query,
        EventHandler<EventArgs> queryHandler,
        Ship scopeShip)
    {
        Interlocked.Increment(ref _auditCalls);
        List<PartNetworkValueReceiver>? receivers = null;
        List<EventHandler<EventArgs>>? receiverHandlers = null;
        List<PartValueColor>? colors = null;
        List<EventHandler<EventArgs>>? colorHandlers = null;

        foreach (EventHandler<EventArgs> sub in Delegate.EnumerateInvocationList(queryHandler))
        {
            if (sub.Target is not PartNetworkValueReceiver receiver
                || receiver.GetType() != typeof(PartNetworkValueReceiver)
                || !Equals(sub.Method, ReceiverOnSubnetworkValueChangedMethod))
                return null;
            if (!ReferenceEquals(receiver._subnetworkValues, query)) return null;
            if (!ReferenceEquals(receiver.Ship, scopeShip)) return null;
            if ((object?)receiver.Rules == null) return null;
            if (receiver.Rules.Mode is not (MultiValueMode.Add or MultiValueMode.Multiply or MultiValueMode.Min or MultiValueMode.Max or MultiValueMode.Average))
                return null;

            EventHandler<EventArgs>? receiverHandler = ReceiverValueChanged(receiver);
            if (receiverHandler == null) return null;
            bool anyColor = false;
            foreach (EventHandler<EventArgs> rxSub in Delegate.EnumerateInvocationList(receiverHandler))
            {
                anyColor = true;
                if (rxSub.Target is not PartValueColor color
                    || color.GetType() != typeof(PartValueColor)
                    || !Equals(rxSub.Method, ValueColorOnValueChangedMethod))
                    return null;

                EventHandler<EventArgs>? colorHandler = ColorChanged(color);
                if (colorHandler == null) return null;
                bool anyVisual = false;
                foreach (EventHandler<EventArgs> colorSub in Delegate.EnumerateInvocationList(colorHandler))
                {
                    anyVisual = true;
                    object? target = colorSub.Target;
                    if (target == null) return null;
                    Type targetType = target.GetType();
                    bool isGraphics = targetType == typeof(PartGraphics) && Equals(colorSub.Method, PartGraphicsOnColorChangedMethod);
                    bool isBlend = targetType == typeof(PartToggledBlendSprites) && Equals(colorSub.Method, PartToggledBlendSpritesOnColorChangedMethod);
                    if (!isGraphics && !isBlend) return null;
                }
                if (!anyVisual) return null;
                (colors ??= []).Add(color);
                (colorHandlers ??= []).Add(colorHandler);
            }
            if (!anyColor) return null;
            (receivers ??= []).Add(receiver);
            (receiverHandlers ??= []).Add(receiverHandler);
        }
        if (receivers == null || colors == null) return null;
        return new AuditEntry(query, scopeShip, queryHandler, receivers.ToArray(), receiverHandlers!.ToArray(), colors.ToArray(), colorHandlers!.ToArray());
    }
}
