using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer.Data;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Networks;
using Cosmoteer.Ships.Networks.Queries;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Graphics;
using Cosmoteer.Ships.Parts.Logic;
using Cosmoteer.Ships.Rendering;
using Halfling.Graphics;
using Halfling.Scene2D;
using Halfling.Timing;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class ThermalValueCoalesceTests
{
    private const string CounterId = Patcher.HarmonyId; // own owner so foreign-owner checks do not pause coalescing
    private static readonly FieldInfo PartComponentRulesField = AccessTools.Field(typeof(PartComponent), "<Rules>k__BackingField");
    private static readonly FieldInfo PartComponentPartField = AccessTools.Field(typeof(PartComponent), "<Part>k__BackingField");
    private static readonly FieldInfo ShipComponentShipField = AccessTools.Field(typeof(ShipComponent), "<Ship>k__BackingField");
    private static readonly FieldInfo ShipRendererField = AccessTools.Field(typeof(Ship), "<Renderer>k__BackingField");
    private static readonly MethodInfo ManagerUpdateMethod = SmoothedActiveSet.Target;
    private static readonly MethodInfo ManagerFixedUpdateMethod = AccessTools.Method(typeof(PartSmoothedValue.SmoothedValueManager), "FixedUpdate")!;
    private static readonly MethodInfo ReceiverOnChangedMethod = AccessTools.Method(typeof(PartNetworkValueReceiver), "OnSubnetworkValueChanged")!;
    private static readonly MethodInfo ValueColorOnChangedMethod = AccessTools.Method(typeof(PartValueColor), "OnValueChanged")!;
    private static readonly MethodInfo PartGraphicsOnColorChangedMethod = AccessTools.Method(typeof(PartGraphics), "OnColorChanged")!;
    private static readonly MethodInfo BlendSpritesOnColorChangedMethod = AccessTools.Method(typeof(PartToggledBlendSprites), "OnColorChanged")!;

    [ThreadStatic] private static int _receiverCalls;
    [ThreadStatic] private static List<object>? _flushOrder;
    [ThreadStatic] private static Action<PartSmoothedValue>? _onSmoothedUpdate;

    [Fact]
    public void KillSwitchAndStayRegisteredGate()
    {
        Assert.False(ThermalValueCoalesce.IsRequested("0"));
        Assert.True(ThermalValueCoalesce.IsRequested(null));
        Assert.True(ThermalValueCoalesce.IsRequested("1"));
        Assert.False(ThermalValueCoalesce.IsRequested(null, "0"));
        Assert.False(ThermalValueCoalesce.IsRequested("1", "0"));
        Assert.True(ThermalValueCoalesce.IsRequested(null, null));
        Assert.True(ThermalValueCoalesce.IsRequested("1", "1"));
        Assert.Equal(ThermalValueCoalesce.Requested ? 1 : 0, ThermalValueCoalesce.Patches.Length);
        Assert.True(SharedGenericRetarget.IsShared(ThermalValueCoalesce.Target));
        Assert.Empty(Patcher.FindR2RInliners(ThermalValueCoalesce.Target));
        // When ColorUpdateStayRegistered is not ready, Initialize(true) refuses to activate coalescing.
        ColorUpdateStayRegistered.Disable();
        Assert.False(ThermalValueCoalesce.Initialize(retargetAvailable: true));
        Assert.False(ThermalValueCoalesce.Ready);
    }

    [Fact]
    public void NativeContractsAndTranspilerArePinned()
    {
        ThermalValueCoalesce.ValidateNative();
        List<CodeInstruction> original = PatchProcessor.GetOriginalInstructions(ThermalValueCoalesce.Target);
        List<CodeInstruction> patched = ThermalValueCoalesce.Transpiler(original).ToList();
        Assert.Equal(original.Count, patched.Count);
        Assert.Single(patched, ci => ci.opcode == OpCodes.Call
            && ci.operand is MethodInfo { DeclaringType.Name: nameof(ThermalValueCoalesce), Name: nameof(ThermalValueCoalesce.DispatchValueChanged) });

        List<CodeInstruction> changed = PatchProcessor.GetOriginalInstructions(ThermalValueCoalesce.Target);
        changed.Insert(0, new CodeInstruction(OpCodes.Nop));
        Assert.Throws<InvalidOperationException>(() => ThermalValueCoalesce.Transpiler(changed).ToList());
    }

    [Fact]
    public void CoalescesRadiatorFanOutToSinglePipeNotificationWithBitExactValues()
    {
        (int vanillaCalls, string vanillaBits, bool vanillaOngoing) = RunThermalScenario(patched: false, radiators: 10, pipes: 50);
        (int patchedCalls, string patchedBits, bool patchedOngoing) = RunThermalScenario(patched: true, radiators: 10, pipes: 50);

        Assert.Equal(10 * 50 * 3, vanillaCalls); // 10 radiators * 50 pipes * 3 frames
        Assert.Equal(1 * 50 * 3, patchedCalls);  // O(P) fan-out: 1 flush * 50 pipes * 3 frames
        Assert.Equal(vanillaBits, patchedBits);  // 100% bit-exact float + color values
        Assert.False(vanillaOngoing);
        Assert.False(patchedOngoing);
    }

    [Fact]
    public void PreservesFirstTouchFlushOrderAcrossMultipleSubnetworks() => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork q1 = CreateSubnetwork(ship, radiators: 3, pipes: 2);
        ThermalSubnetwork q2 = CreateSubnetwork(ship, radiators: 3, pipes: 2);

        // Interleave radiators: Q1[0], Q2[0], Q1[1], Q2[1], Q1[2], Q2[2] -> first-touch order [Q1, Q2].
        for (int i = 0; i < 3; i++)
        {
            manager._nonDeterministicValues.Add(q1.Radiators[i]);
            manager._nonDeterministicValues.Add(q2.Radiators[i]);
        }

        _flushOrder = [];
        try
        {
            SetTargets(q1, [0.3f, 0.7f, 0.9f]);
            SetTargets(q2, [0.2f, 0.5f, 0.8f]);
            InvokeUpdate(manager, 0.1f);
            Assert.Equal([q1.Query, q2.Query], _flushOrder);

            // Reverse order in manager list -> first-touch order [Q2, Q1].
            manager._nonDeterministicValues.Clear();
            for (int i = 0; i < 3; i++)
            {
                manager._nonDeterministicValues.Add(q2.Radiators[i]);
                manager._nonDeterministicValues.Add(q1.Radiators[i]);
            }
            _flushOrder.Clear();
            SetTargets(q1, [0.1f, 0.2f, 0.3f]);
            SetTargets(q2, [0.9f, 0.8f, 0.7f]);
            InvokeUpdate(manager, 0.1f);
            Assert.Equal([q2.Query, q1.Query], _flushOrder);
        }
        finally
        {
            _flushOrder = null;
        }
    });

    [Theory]
    [InlineData("query")]
    [InlineData("receiver")]
    [InlineData("color")]
    [InlineData("otherShip")]
    [InlineData("polledReceiver")]
    public void UnknownOrNonMatchingSubscriberFallsBackImmediatelyToVanilla(string kind) => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 5, pipes: 4);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        int unknownCalls = 0;
        switch (kind)
        {
            case "query":
                net.Query.ValueChanged += (_, _) => unknownCalls++;
                break;
            case "receiver":
                net.Pipes[0].Receiver.ValueChanged += (_, _) => unknownCalls++;
                break;
            case "color":
                net.Pipes[0].Color.ColorChanged += (_, _) => unknownCalls++;
                break;
            case "otherShip":
                Ship otherShip = CreateShip();
                SetPartShip(net.Pipes[0].Part, otherShip);
                break;
            case "polledReceiver":
                // Remove Color listener from pipe 0 so receiver has 0 listeners (polled-only).
                net.Pipes[0].Receiver.ValueChanged -= ValueColorOnChangedMethod.CreateDelegate<EventHandler<EventArgs>>(net.Pipes[0].Color);
                break;
        }

        _receiverCalls = 0;
        SetTargets(net, [0.2f, 0.4f, 0.6f, 0.8f, 1.0f]);
        InvokeUpdate(manager, 0.1f);

        // Must NOT defer: all 5 radiators notify all 4 pipes immediately (5 * 4 = 20).
        Assert.Equal(5 * 4, _receiverCalls);
        if (kind is "query" or "receiver" or "color") Assert.Equal(5, unknownCalls);
    });

    [Fact]
    public void NestedParentQueryPropagatesImmediatelyWhileTerminalParentCoalesces() => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);

        // Child subnetwork C with 5 radiators feeding parent subnetwork P with 10 visual-only pipes.
        ThermalSubnetwork child = CreateSubnetwork(ship, radiators: 5, pipes: 0);
        ThermalSubnetwork parent = CreateSubnetwork(ship, radiators: 0, pipes: 10);
        AddQueryEntry(parent.Query, child.Query);
        manager._nonDeterministicValues.AddRange(child.Radiators);

        // Build expected exact vanilla float sequence to assert bit-exact TotalValue and Receiver.Value.
        float[] targets = [0.13f, 0.27f, 0.41f, 0.67f, 0.89f];
        SetTargets(child, targets);

        float expectedChildTotal = 0f;
        float expectedParentTotal = 0f;
        foreach (float t in targets)
        {
            float nextChild = expectedChildTotal + t;
            float deltaParent = nextChild - expectedChildTotal;
            expectedChildTotal = nextChild;
            expectedParentTotal += deltaParent;
        }

        _receiverCalls = 0;
        InvokeUpdate(manager, 1f); // dt=1 with MaxDelta=10 reaches target in one step

        // Parent is terminal -> 10 pipes notified ONCE instead of 5*10 = 50 times.
        Assert.Equal(10, _receiverCalls);
        Assert.Equal(BitConverter.SingleToInt32Bits(expectedChildTotal), BitConverter.SingleToInt32Bits(child.Query.TotalValue));
        Assert.Equal(BitConverter.SingleToInt32Bits(expectedParentTotal), BitConverter.SingleToInt32Bits(parent.Query.TotalValue));
        Assert.All(parent.Pipes, p => Assert.Equal(BitConverter.SingleToInt32Bits(expectedParentTotal), BitConverter.SingleToInt32Bits(p.Receiver.Value)));

        // If parent itself feeds a grandparent query G, parent is no longer terminal and falls back immediately!
        ThermalSubnetwork grand = CreateSubnetwork(ship, radiators: 0, pipes: 2);
        AddQueryEntry(grand.Query, parent.Query);
        _receiverCalls = 0;
        SetTargets(child, [0.9f, 0.8f, 0.7f, 0.6f, 0.5f]);
        InvokeUpdate(manager, 1f);
        // Parent's 10 pipes notified 5 times (50) + grandparent's 2 pipes coalesced to 1 time (2) = 52.
        Assert.Equal(5 * 10 + 1 * 2, _receiverCalls);
    });

    [Fact]
    public void FixedUpdateAndOutsideScopeNeverDefer() => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 4, pipes: 5);
        manager._deterministicValues.AddRange(net.Radiators);

        _receiverCalls = 0;
        SetTargets(net, [0.2f, 0.4f, 0.6f, 0.8f]);
        var updater = (FixedUpdater)RuntimeHelpers.GetUninitializedObject(typeof(FixedUpdater));
        AccessTools.Field(typeof(FixedUpdater), "<Interval>k__BackingField").SetValue(updater, (Time)0.1f);
        ManagerFixedUpdateMethod.Invoke(manager, [updater, CreateSceneRoot(0.1f)]);

        // FixedUpdate must NEVER coalesce: 4 radiators * 5 pipes = 20.
        Assert.Equal(4 * 5, _receiverCalls);

        // Direct update outside SmoothedValueManager.Update also never defers.
        _receiverCalls = 0;
        SetTargets(net, [0.9f, 0.7f, 0.5f, 0.3f]);
        foreach (PartSmoothedValue rad in net.Radiators) rad.UpdateValue(0.1f);
        Assert.Equal(4 * 5, _receiverCalls);
    });

    [Fact]
    public void ReentrantUpdateFallsBackImmediatelyAndExceptionAlwaysFlushesAndCleansUp() => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager outerManager = CreateManager(ship);
        PartSmoothedValue.SmoothedValueManager innerManager = CreateManager(ship);
        ThermalSubnetwork outerNet = CreateSubnetwork(ship, radiators: 3, pipes: 4);
        ThermalSubnetwork innerNet = CreateSubnetwork(ship, radiators: 3, pipes: 2);
        outerManager._nonDeterministicValues.AddRange(outerNet.Radiators);
        innerManager._nonDeterministicValues.AddRange(innerNet.Radiators);

        // Re-entrancy: after outer radiator 0 updates, trigger innerManager.Update re-entrantly.
        int callsInsideInner = 0;
        var reenterHook = new Harmony(CounterId + ".reenter");
        try
        {
            reenterHook.Patch(AccessTools.Method(typeof(PartSmoothedValue), "UpdateValue"),
                postfix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(InvokeSmoothedCallback)));

            bool triggered = false;
            _onSmoothedUpdate = v =>
            {
                if (!triggered && ReferenceEquals(v, outerNet.Radiators[0]))
                {
                    triggered = true;
                    int before = _receiverCalls;
                    SetTargets(innerNet, [0.3f, 0.6f, 0.9f]);
                    InvokeUpdate(innerManager, 0.1f);
                    callsInsideInner = _receiverCalls - before;
                }
            };

            _receiverCalls = 0;
            SetTargets(outerNet, [0.2f, 0.5f, 0.8f]);
            InvokeUpdate(outerManager, 0.1f);

            // Inner re-entrant update fell back immediately to vanilla: 3 * 2 = 6 calls during inner!
            Assert.Equal(3 * 2, callsInsideInner);
            // Outer still coalesced its 3 radiators into 1 flush of 4 pipes: total = 6 + 4 = 10.
            Assert.Equal(6 + 4, _receiverCalls);

            // Exception mid-Update: radiator 0 mutates outerNet, radiator 1 throws -> finally flushes outerNet & cleans up!
            _onSmoothedUpdate = v =>
            {
                if (ReferenceEquals(v, outerNet.Radiators[1])) throw new InvalidOperationException("boom");
            };
            _receiverCalls = 0;
            SetTargets(outerNet, [0.95f, 0.1f, 0.1f]);
            TargetInvocationException tie = Assert.Throws<TargetInvocationException>(() => InvokeUpdate(outerManager, 1f));
            Assert.Equal("boom", Assert.IsType<InvalidOperationException>(tie.InnerException).Message);
            // outerNet was flushed in finally despite the throw (4 pipes notified once), and receivers see updated TotalValue.
            Assert.Equal(4, _receiverCalls);
            float expectedAvg = outerNet.Query.TotalValue / outerNet.Query.ValueCount;
            Assert.All(outerNet.Pipes, p => Assert.Equal(BitConverter.SingleToInt32Bits(expectedAvg), BitConverter.SingleToInt32Bits(p.Receiver.Value)));

            // Subsequent update still coalesces cleanly (no leaked scope state!).
            _onSmoothedUpdate = null;
            _receiverCalls = 0;
            SetTargets(outerNet, [0.1f, 0.2f, 0.3f]);
            InvokeUpdate(outerManager, 1f);
            Assert.Equal(4, _receiverCalls);

            // Exception thrown during Exit flush (e.g. broken renderer) still cleans up Flushing/Order/Deferred in finally.
            ShipRenderer savedRenderer = (ShipRenderer)ShipRendererField.GetValue(ship)!;
            ShipRendererField.SetValue(ship, null);
            try
            {
                // Clear Dirty flag on pipe 0 (PartGraphics) so OnColorChanged tries to read Ship.Renderer and throws NRE during flush.
                var gfx0 = (PartGraphics)outerNet.Pipes[0].Visual;
                AccessTools.Field(typeof(PartGraphics), "_colorUpdateStatus").SetValue(gfx0, 0);
                SetTargets(outerNet, [0.9f, 0.8f, 0.7f]);
                TargetInvocationException flushTie = Assert.Throws<TargetInvocationException>(() => InvokeUpdate(outerManager, 1f));
                Assert.IsType<NullReferenceException>(flushTie.InnerException);
            }
            finally
            {
                ShipRendererField.SetValue(ship, savedRenderer);
            }

            // Next update still coalesces cleanly after flush exception!
            _receiverCalls = 0;
            SetTargets(outerNet, [0.2f, 0.4f, 0.6f]);
            InvokeUpdate(outerManager, 1f);
            Assert.Equal(4, _receiverCalls);
        }
        finally
        {
            _onSmoothedUpdate = null;
            reenterHook.UnpatchAll(CounterId + ".reenter");
        }
    });

    [Fact]
    public void BlueprintInstantiationWorksThroughSharedGenericCodeAndRestoresOnUnpatch()
    {
        Patched(withCounter: false, () =>
        {
            var subnet = new PartSubnetwork<BlueprintPart, BlueprintPartComponent>(null!);
            var cache = new SubnetworkQueryCache<BlueprintPart, BlueprintPartComponent>(subnet);
            var bpQuery = new SubnetworkValueQueryResult<BlueprintPart, BlueprintPartComponent>(cache, default);
            var fakeVal = new FakeNetworkValue(1f);
            bpQuery._data.Add(new NetworkValueData(fakeVal, 1f));
            bpQuery._dataIndices.Add(fakeVal, 0);
            bpQuery.TotalValue = 1f;
            int bpCalls = 0;
            bpQuery.ValueChanged += (_, _) => bpCalls++;

            // Outside scope: blueprint query invokes normally through shared canonical code.
            fakeVal.Set(2.5f);
            MethodInfo bpOnChanged = typeof(SubnetworkValueQueryResult<BlueprintPart, BlueprintPartComponent>).GetMethod("OnValueChanged", BindingFlags.Instance | BindingFlags.NonPublic)!;
            bpOnChanged.Invoke(bpQuery, [fakeVal, EventArgs.Empty]);
            Assert.Equal(1, bpCalls);
            Assert.Equal(2.5f, bpQuery.TotalValue);

            // Even inside a live SmoothedValueManager scope, blueprint query falls back immediately.
            ThermalValueCoalesce.ScopeToken token = ThermalValueCoalesce.Enter(CreateManager(CreateShip()));
            try
            {
                fakeVal.Set(4f);
                bpOnChanged.Invoke(bpQuery, [fakeVal, EventArgs.Empty]);
                Assert.Equal(2, bpCalls);
                Assert.Equal(4f, bpQuery.TotalValue);
            }
            finally
            {
                ThermalValueCoalesce.Exit(token);
            }
        });

        // After unpatch + RestoreIfUnpatched, true vanilla blueprint query runs cleanly.
        var postSubnet = new PartSubnetwork<BlueprintPart, BlueprintPartComponent>(null!);
        var postCache = new SubnetworkQueryCache<BlueprintPart, BlueprintPartComponent>(postSubnet);
        var postQuery = new SubnetworkValueQueryResult<BlueprintPart, BlueprintPartComponent>(postCache, default);
        var postVal = new FakeNetworkValue(1f);
        postQuery._data.Add(new NetworkValueData(postVal, 1f));
        postQuery._dataIndices.Add(postVal, 0);
        postQuery.TotalValue = 1f;
        postVal.Set(3f);
        typeof(SubnetworkValueQueryResult<BlueprintPart, BlueprintPartComponent>)
            .GetMethod("OnValueChanged", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(postQuery, [postVal, EventArgs.Empty]);
        Assert.Equal(3f, postQuery.TotalValue);
    }

    [Fact]
    public void ForeignHarmonyOwnerPausesAndResumesCoalescing() => Patched(withCounter: true, () =>
    {
        const string foreignId = "performance.tests.foreign-thermal-coalesce";
        var foreign = new Harmony(foreignId);
        try
        {
            foreign.Patch(AccessTools.Method(typeof(PartGraphics), "OnColorChanged"),
                prefix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(NoopPrefix)));
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.False(ThermalValueCoalesce.Active);

            // While paused, falls back immediately to vanilla.
            Ship ship = CreateShip();
            PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
            ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 4, pipes: 3);
            manager._nonDeterministicValues.AddRange(net.Radiators);
            _receiverCalls = 0;
            SetTargets(net, [0.2f, 0.4f, 0.6f, 0.8f]);
            InvokeUpdate(manager, 0.1f);
            Assert.Equal(4 * 3, _receiverCalls);

            foreign.UnpatchAll(foreignId);
            BlueprintToggleEvaluation.BeginValidatedUpdate();
            BlueprintToggleEvaluation.EndValidatedUpdate();
            Assert.True(ThermalValueCoalesce.Active);

            _receiverCalls = 0;
            SetTargets(net, [0.9f, 0.7f, 0.5f, 0.3f]);
            InvokeUpdate(manager, 0.1f);
            Assert.Equal(1 * 3, _receiverCalls);
        }
        finally
        {
            foreign.UnpatchAll(foreignId);
        }
    });

    [Fact]
    public void WorksWhenSmoothedActiveSetFallsThroughToVanillaUpdate() => Patched(withCounter: true, () =>
    {
        // SmoothedActiveSet is NOT validated here, so Prefix falls through to vanilla SmoothedValueManager.Update.
        SmoothedActiveSet.EndFrame();
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 6, pipes: 8);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        _receiverCalls = 0;
        SetTargets(net, [0.1f, 0.2f, 0.3f, 0.4f, 0.5f, 0.6f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(1 * 8, _receiverCalls);
    });

    [Fact]
    public void DisabledOrPausedStayRegisteredDisablesThermalCoalesce() => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 4, pipes: 3);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        // Pause StayRegistered via foreign owner -> ThermalValueCoalesce.Active becomes false -> vanilla fan-out.
        ColorUpdateStayRegistered.SetForeign("test");
        Assert.False(ThermalValueCoalesce.Active);
        _receiverCalls = 0;
        SetTargets(net, [0.2f, 0.4f, 0.6f, 0.8f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(4 * 3, _receiverCalls);

        // Restore StayRegistered -> coalescing resumes.
        ColorUpdateStayRegistered.SetForeign(null);
        Assert.True(ThermalValueCoalesce.Active);
        _receiverCalls = 0;
        SetTargets(net, [0.9f, 0.7f, 0.5f, 0.3f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(1 * 3, _receiverCalls);

        // Disable StayRegistered completely -> ThermalValueCoalesce.Active becomes false -> vanilla fan-out.
        ColorUpdateStayRegistered.Disable();
        Assert.False(ThermalValueCoalesce.Active);
        _receiverCalls = 0;
        SetTargets(net, [0.1f, 0.2f, 0.3f, 0.4f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(4 * 3, _receiverCalls);
    });

    [Theory]
    [InlineData("query")]
    [InlineData("receiver")]
    [InlineData("color")]
    public void AuditCacheInvalidatesWhenAnySubscriptionLevelMutates(string level) => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 4, pipes: 3);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        // Cold frame: 1 audit, coalesced.
        long auditsBefore = ThermalValueCoalesce.AuditCallCount;
        _receiverCalls = 0;
        SetTargets(net, [0.2f, 0.4f, 0.6f, 0.8f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(1 * 3, _receiverCalls);
        Assert.Equal(auditsBefore + 1, ThermalValueCoalesce.AuditCallCount);

        // Warm frame: 0 additional audits, still coalesced.
        _receiverCalls = 0;
        SetTargets(net, [0.3f, 0.5f, 0.7f, 0.9f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(1 * 3, _receiverCalls);
        Assert.Equal(auditsBefore + 1, ThermalValueCoalesce.AuditCallCount);

        // Mutate the chosen subscription level with an unknown listener -> cache invalidated, re-audited once, immediate vanilla.
        int unknownCalls = 0;
        EventHandler<EventArgs> unknown = (_, _) => unknownCalls++;
        switch (level)
        {
            case "query": net.Query.ValueChanged += unknown; break;
            case "receiver": net.Pipes[0].Receiver.ValueChanged += unknown; break;
            case "color": net.Pipes[0].Color.ColorChanged += unknown; break;
        }
        _receiverCalls = 0;
        SetTargets(net, [0.9f, 0.7f, 0.5f, 0.3f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(4 * 3, _receiverCalls);
        Assert.Equal(4, unknownCalls);
        // Only 1 re-audit for the entire scope (per-scope negative cache suppresses the other 3 radiators!).
        Assert.Equal(auditsBefore + 2, ThermalValueCoalesce.AuditCallCount);

        // Remove unknown listener -> next scope resets negative cache, re-audits once, coalesces again!
        switch (level)
        {
            case "query": net.Query.ValueChanged -= unknown; break;
            case "receiver": net.Pipes[0].Receiver.ValueChanged -= unknown; break;
            case "color": net.Pipes[0].Color.ColorChanged -= unknown; break;
        }
        _receiverCalls = 0;
        SetTargets(net, [0.1f, 0.2f, 0.3f, 0.4f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(1 * 3, _receiverCalls);
        Assert.Equal(auditsBefore + 3, ThermalValueCoalesce.AuditCallCount);

        // Next warm frame hits the refreshed cache (0 additional audits).
        _receiverCalls = 0;
        SetTargets(net, [0.8f, 0.6f, 0.4f, 0.2f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(1 * 3, _receiverCalls);
        Assert.Equal(auditsBefore + 3, ThermalValueCoalesce.AuditCallCount);
    });

    [Theory]
    [InlineData("query")]
    [InlineData("receiver")]
    [InlineData("color")]
    public void MidScopeListenerMutationFallsBackImmediatelyWithoutDoubleFlush(string level) => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 4, pipes: 2);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        // Warm up AuditCache so radiator 0 takes the warm path and defers net.Query.
        SetTargets(net, [0.1f, 0.2f, 0.3f, 0.4f]);
        InvokeUpdate(manager, 0.1f);

        int unknownCalls = 0;
        EventHandler<EventArgs> unknown = (_, _) => unknownCalls++;
        var hook = new Harmony(CounterId + ".midscope");
        try
        {
            hook.Patch(AccessTools.Method(typeof(PartSmoothedValue), "UpdateValue"),
                postfix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(InvokeSmoothedCallback)));

            // After radiator 0 defers net.Query, attach an unknown listener before radiator 1 runs.
            bool mutated = false;
            _onSmoothedUpdate = v =>
            {
                if (!mutated && ReferenceEquals(v, net.Radiators[0]))
                {
                    mutated = true;
                    switch (level)
                    {
                        case "query": net.Query.ValueChanged += unknown; break;
                        case "receiver": net.Pipes[0].Receiver.ValueChanged += unknown; break;
                        case "color": net.Pipes[0].Color.ColorChanged += unknown; break;
                    }
                }
            };

            _receiverCalls = 0;
            SetTargets(net, [0.9f, 0.8f, 0.7f, 0.6f]);
            InvokeUpdate(manager, 0.1f);

            // Radiator 0 was deferred (0 immediate calls); radiators 1, 2, 3 fell back immediately (3 * 2 = 6 calls),
            // and Exit did NOT double-flush because net.Query was removed from Deferred on radiator 1.
            Assert.Equal(3 * 2, _receiverCalls);
            Assert.Equal(3, unknownCalls);
        }
        finally
        {
            _onSmoothedUpdate = null;
            hook.UnpatchAll(CounterId + ".midscope");
        }
    });

    [Theory]
    [InlineData("query")]
    [InlineData("receiver")]
    [InlineData("color")]
    public void PostLastRadiatorListenerMutationDoesNotInvokeNewListener(string level)
    {
        (int vanillaUnknown, string vanillaBits, bool vanillaNeedsRefresh0, PartGraphics.ColorUpdateFlags vanillaStatus0) =
            RunPostLastRadiatorMutation(patched: false, level);
        (int patchedUnknown, string patchedBits, bool patchedNeedsRefresh0, PartGraphics.ColorUpdateFlags patchedStatus0) =
            RunPostLastRadiatorMutation(patched: true, level);

        Assert.Equal(0, vanillaUnknown);
        Assert.Equal(0, patchedUnknown);
        Assert.Equal(vanillaBits, patchedBits);
        Assert.Equal(vanillaNeedsRefresh0, patchedNeedsRefresh0);
        Assert.True(patchedNeedsRefresh0);
        Assert.Equal(vanillaStatus0, patchedStatus0);
        Assert.True(patchedStatus0.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
        Assert.True(patchedStatus0.HasFlag(PartGraphics.ColorUpdateFlags.Registered));
    }

    [Theory]
    [InlineData("query")]
    [InlineData("receiver")]
    [InlineData("color")]
    public void PostLastRadiatorListenerRemovalDoesNotInvokeDetachedListener(string level) => Patched(withCounter: false, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 3, pipes: 2);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        // Warm up cache and clear Dirty/_needsRefresh on pipe 0.
        SetTargets(net, [0.1f, 0.2f, 0.3f]);
        InvokeUpdate(manager, 0.1f);
        _ = net.Pipes[0].Color.Color;
        _ = net.Pipes[1].Color.Color;
        var gfx0 = (PartGraphics)net.Pipes[0].Visual;
        gfx0._colorUpdateStatus &= ~PartGraphics.ColorUpdateFlags.Dirty;
        float rx0Before = net.Pipes[0].Receiver.Value;

        var hook = new Harmony(CounterId + ".postlastremove");
        try
        {
            hook.Patch(AccessTools.Method(typeof(PartSmoothedValue), "UpdateValue"),
                postfix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(InvokeSmoothedCallback)));

            bool detached = false;
            _onSmoothedUpdate = v =>
            {
                if (!detached && ReferenceEquals(v, net.Radiators[2]))
                {
                    detached = true;
                    switch (level)
                    {
                        case "query":
                            net.Query.ValueChanged -= ReceiverOnChangedMethod.CreateDelegate<EventHandler<EventArgs>>(net.Pipes[0].Receiver);
                            break;
                        case "receiver":
                            net.Pipes[0].Receiver.ValueChanged -= ValueColorOnChangedMethod.CreateDelegate<EventHandler<EventArgs>>(net.Pipes[0].Color);
                            break;
                        case "color":
                            net.Pipes[0].Color.ColorChanged -= PartGraphicsOnColorChangedMethod.CreateDelegate<EventHandler<EventArgs>>(gfx0);
                            break;
                    }
                }
            };

            SetTargets(net, [0.9f, 0.8f, 0.7f]);
            InvokeUpdate(manager, 0.1f);

            float expectedAvg = net.Query.TotalValue / net.Query.ValueCount;
            // Pipe 1 remained subscribed at all levels and received the updated value.
            Assert.Equal(BitConverter.SingleToInt32Bits(expectedAvg), BitConverter.SingleToInt32Bits(net.Pipes[1].Receiver.Value));
            Assert.True(net.Pipes[1].Color._needsRefresh);

            // Detached listener at the chosen level was NOT invoked at Exit.
            switch (level)
            {
                case "query":
                    Assert.Equal(BitConverter.SingleToInt32Bits(rx0Before), BitConverter.SingleToInt32Bits(net.Pipes[0].Receiver.Value));
                    Assert.False(net.Pipes[0].Color._needsRefresh);
                    Assert.False(gfx0._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
                    break;
                case "receiver":
                    Assert.Equal(BitConverter.SingleToInt32Bits(expectedAvg), BitConverter.SingleToInt32Bits(net.Pipes[0].Receiver.Value));
                    Assert.False(net.Pipes[0].Color._needsRefresh);
                    Assert.False(gfx0._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
                    break;
                case "color":
                    Assert.Equal(BitConverter.SingleToInt32Bits(expectedAvg), BitConverter.SingleToInt32Bits(net.Pipes[0].Receiver.Value));
                    Assert.True(net.Pipes[0].Color._needsRefresh);
                    Assert.False(gfx0._colorUpdateStatus.HasFlag(PartGraphics.ColorUpdateFlags.Dirty));
                    break;
            }
        }
        finally
        {
            _onSmoothedUpdate = null;
            hook.UnpatchAll(CounterId + ".postlastremove");
        }
    });

    [Theory]
    [InlineData("rebindQuery")]
    [InlineData("clearQuery")]
    [InlineData("otherShip")]
    [InlineData("detachShip")]
    public void DetachOrRebindInvalidatesCachedAuditEntry(string kind) => Patched(withCounter: true, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 3, pipes: 2);
        manager._nonDeterministicValues.AddRange(net.Radiators);

        // Warm cache.
        SetTargets(net, [0.2f, 0.4f, 0.6f]);
        InvokeUpdate(manager, 0.1f);
        long auditsAfterWarm = ThermalValueCoalesce.AuditCallCount;

        // Mutate receiver binding/ship without changing net.Query.ValueChanged delegate identity.
        PartNetworkValueReceiver rx0 = net.Pipes[0].Receiver;
        switch (kind)
        {
            case "rebindQuery":
                ThermalSubnetwork other = CreateSubnetwork(ship, radiators: 0, pipes: 0);
                rx0._subnetworkValues = other.Query;
                break;
            case "clearQuery":
                // Clear receiver 0's query binding and detach its handler only on receiver 0? No, keep handler to simulate stale cache check.
                rx0._subnetworkValues = null;
                break;
            case "otherShip":
                SetPartShip(net.Pipes[0].Part, CreateShip());
                break;
            case "detachShip":
                SetPartShip(net.Pipes[0].Part, null!);
                break;
        }

        if (kind == "clearQuery")
        {
            // Direct fallback invokes receiver 0 whose _subnetworkValues is null -> NRE in vanilla OnSubnetworkValueChanged (proves fallback ran immediately on radiator 0!).
            SetTargets(net, [0.9f, 0.8f, 0.7f]);
            TargetInvocationException tie = Assert.Throws<TargetInvocationException>(() => InvokeUpdate(manager, 0.1f));
            Assert.IsType<NullReferenceException>(tie.InnerException);
            Assert.Equal(auditsAfterWarm + 1, ThermalValueCoalesce.AuditCallCount);
            return;
        }

        _receiverCalls = 0;
        SetTargets(net, [0.9f, 0.8f, 0.7f]);
        InvokeUpdate(manager, 0.1f);
        Assert.Equal(3 * 2, _receiverCalls);
        Assert.Equal(auditsAfterWarm + 1, ThermalValueCoalesce.AuditCallCount);
    });

    [Fact]
    public void WarmCoalescedScopeAllocatesZeroBytes() => Patched(withCounter: false, () =>
    {
        Ship ship = CreateShip();
        PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
        ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 10, pipes: 20);
        manager._nonDeterministicValues.AddRange(net.Radiators);
        SceneRoot root = CreateSceneRoot(0.05f);
        var update = (Action<PartSmoothedValue.SmoothedValueManager, SceneRoot>)Delegate.CreateDelegate(
            typeof(Action<PartSmoothedValue.SmoothedValueManager, SceneRoot>), ManagerUpdateMethod);

        // Warm up JIT, per-thread ScopeState, AuditCache, and PartGraphics BeforeDraw registration.
        SetTargets(net, [0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f]);
        update(manager, root);
        SetTargets(net, [0.9f, 0.9f, 0.9f, 0.9f, 0.9f, 0.9f, 0.9f, 0.9f, 0.9f, 0.9f]);
        update(manager, root);

        long auditsBefore = ThermalValueCoalesce.AuditCallCount;
        float[] targetsA = [0.2f, 0.3f, 0.4f, 0.5f, 0.6f, 0.7f, 0.8f, 0.9f, 0.1f, 0.25f];
        float[] targetsB = [0.8f, 0.7f, 0.6f, 0.5f, 0.4f, 0.3f, 0.2f, 0.1f, 0.9f, 0.75f];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++)
        {
            float[] t = (i & 1) == 0 ? targetsA : targetsB;
            for (int r = 0; r < net.Targets.Length; r++) net.Targets[r].Value = t[r];
            update(manager, root);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(auditsBefore, ThermalValueCoalesce.AuditCallCount);
    });

    // ---- Helpers -----------------------------------------------------------------------------------------------------

    private static (int UnknownCalls, string Bits, bool NeedsRefresh0, PartGraphics.ColorUpdateFlags Status0) RunPostLastRadiatorMutation(bool patched, string level)
    {
        int unknownCalls = 0;
        string bits = "";
        bool needsRefresh0 = false;
        PartGraphics.ColorUpdateFlags status0 = 0;

        void RunBody()
        {
            Ship ship = CreateShip();
            PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
            ThermalSubnetwork net = CreateSubnetwork(ship, radiators: 3, pipes: 2);
            manager._nonDeterministicValues.AddRange(net.Radiators);

            // Warm up frame 1 and clear Dirty/_needsRefresh on pipe 0 so frame 2 must re-dirty it.
            SetTargets(net, [0.1f, 0.2f, 0.3f]);
            InvokeUpdate(manager, 0.1f);
            _ = net.Pipes[0].Color.Color;
            var gfx0 = (PartGraphics)net.Pipes[0].Visual;
            gfx0._colorUpdateStatus &= ~PartGraphics.ColorUpdateFlags.Dirty;

            EventHandler<EventArgs> unknown = (_, _) => unknownCalls++;
            var hook = new Harmony(CounterId + ".postlast");
            try
            {
                hook.Patch(AccessTools.Method(typeof(PartSmoothedValue), "UpdateValue"),
                    postfix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(InvokeSmoothedCallback)));

                // Attach unknown listener AFTER the final radiator (radiator 3 of 3) updates.
                bool mutated = false;
                _onSmoothedUpdate = v =>
                {
                    if (!mutated && ReferenceEquals(v, net.Radiators[2]))
                    {
                        mutated = true;
                        switch (level)
                        {
                            case "query": net.Query.ValueChanged += unknown; break;
                            case "receiver": net.Pipes[0].Receiver.ValueChanged += unknown; break;
                            case "color": net.Pipes[0].Color.ColorChanged += unknown; break;
                        }
                    }
                };

                SetTargets(net, [0.9f, 0.8f, 0.7f]);
                InvokeUpdate(manager, 0.1f);

                needsRefresh0 = net.Pipes[0].Color._needsRefresh;
                status0 = gfx0._colorUpdateStatus;
                bits = BitConverter.SingleToInt32Bits(net.Query.TotalValue).ToString("X8") + ":"
                    + string.Join(",", net.Pipes.Select(p =>
                    {
                        Color c = p.Color.Color;
                        return $"{BitConverter.SingleToInt32Bits(p.Receiver.Value):X8}/{BitConverter.SingleToInt32Bits(c.A):X8}";
                    }));
            }
            finally
            {
                _onSmoothedUpdate = null;
                hook.UnpatchAll(CounterId + ".postlast");
            }
        }

        if (patched)
            Patched(withCounter: false, RunBody);
        else
            RunBody();

        return (unknownCalls, bits, needsRefresh0, status0);
    }

    private static (int Calls, string Bits, bool Ongoing) RunThermalScenario(bool patched, int radiators, int pipes)
    {
        int calls = 0;
        string bits = "";
        bool ongoing = false;

        void RunBody()
        {
            Ship ship = CreateShip();
            PartSmoothedValue.SmoothedValueManager manager = CreateManager(ship);
            ThermalSubnetwork net = CreateSubnetwork(ship, radiators, pipes);
            manager._nonDeterministicValues.AddRange(net.Radiators);

            _receiverCalls = 0;
            for (int frame = 0; frame < 3; frame++)
            {
                float[] targets = Enumerable.Range(0, radiators)
                    .Select(i => ((i + 1) * 0.073f + (frame + 1) * 0.131f) % 1f)
                    .ToArray();
                SetTargets(net, targets);
                InvokeUpdate(manager, 0.05f + frame * 0.01f);
                ongoing |= net.Cache.ResourceOperationOngoing;
            }
            calls = _receiverCalls;
            bits = BitConverter.SingleToInt32Bits(net.Query.TotalValue).ToString("X8") + ":"
                + string.Join(",", net.Pipes.Select(p =>
                {
                    Color c = p.Color.Color;
                    return $"{BitConverter.SingleToInt32Bits(p.Receiver.Value):X8}/{BitConverter.SingleToInt32Bits(c.A):X8}";
                }));
        }

        if (patched)
        {
            Patched(withCounter: true, RunBody);
        }
        else
        {
            var counter = new Harmony(CounterId + ".vanilla");
            try
            {
                counter.Patch(ReceiverOnChangedMethod, postfix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(CountReceiver)));
                RunBody();
            }
            finally
            {
                counter.UnpatchAll(CounterId + ".vanilla");
            }
        }
        return (calls, bits, ongoing);
    }

    private static void Patched(bool withCounter, Action body)
    {
        var own = new Harmony(Patcher.HarmonyId);
        bool enabledRetarget = false;
        try
        {
            if (!SharedGenericRetarget.IsEnabled)
            {
                Assert.True(SharedGenericRetarget.Enable([ThermalValueCoalesce.Target], out string? retargetError), retargetError);
                enabledRetarget = true;
            }
            own.Patch(SmoothedActiveSet.Target,
                prefix: new HarmonyMethod(typeof(SmoothedActiveSet), nameof(SmoothedActiveSet.Prefix)),
                finalizer: new HarmonyMethod(typeof(SmoothedActiveSet), nameof(SmoothedActiveSet.Finalizer)));
            own.Patch(ColorUpdateStayRegistered.Target,
                transpiler: new HarmonyMethod(typeof(ColorUpdateStayRegistered), nameof(ColorUpdateStayRegistered.Transpiler)));
            own.Patch(ThermalValueCoalesce.Target,
                transpiler: new HarmonyMethod(typeof(ThermalValueCoalesce), nameof(ThermalValueCoalesce.Transpiler)));
            if (withCounter)
                own.Patch(ReceiverOnChangedMethod, postfix: new HarmonyMethod(typeof(ThermalValueCoalesceTests), nameof(CountReceiver)));
            Assert.True(ColorUpdateStayRegistered.InitializeInstalled());
            Assert.True(ThermalValueCoalesce.InitializeInstalled());
            Assert.True(ThermalValueCoalesce.Active);
            body();
        }
        finally
        {
            ThermalValueCoalesce.Disable();
            ThermalValueCoalesce.SetForeign(null);
            ColorUpdateStayRegistered.Disable();
            ColorUpdateStayRegistered.SetForeign(null);
            if (enabledRetarget)
            {
                Assert.True(SharedGenericRetarget.Disable());
                _ = SharedGenericRetarget.TakeFailed();
            }
            own.UnpatchAll(Patcher.HarmonyId);
            _ = SharedGenericRetarget.RestoreIfUnpatched(ThermalValueCoalesce.Target);
        }
    }

    private static void NoopPrefix() { }

    private static void CountReceiver(PartNetworkValueReceiver __instance)
    {
        _receiverCalls++;
        if (_flushOrder != null && __instance._subnetworkValues != null && (_flushOrder.Count == 0 || !ReferenceEquals(_flushOrder[^1], __instance._subnetworkValues)))
            _flushOrder.Add(__instance._subnetworkValues);
    }

    private static void InvokeSmoothedCallback(PartSmoothedValue __instance) => _onSmoothedUpdate?.Invoke(__instance);

    private sealed record Pipe(Part Part, PartNetworkValueReceiver Receiver, PartValueColor Color, object Visual);

    private sealed record ThermalSubnetwork(
        SubnetworkQueryCache<Part, PartComponent> Cache,
        SubnetworkValueQueryResult<Part, PartComponent> Query,
        PartSmoothedValue[] Radiators,
        PartToggleValueSelector[] Targets,
        Pipe[] Pipes);

    private static ThermalSubnetwork CreateSubnetwork(Ship ship, int radiators, int pipes)
    {
        var subnet = new PartSubnetwork<Part, PartComponent>(null!);
        var cache = new SubnetworkQueryCache<Part, PartComponent>(subnet);
        var query = new SubnetworkValueQueryResult<Part, PartComponent>(cache, default);

        var radRules = New<PartSmoothedValueRules>();
        radRules.MaxDelta = new ModifiableFloat(10f);

        var rads = new PartSmoothedValue[radiators];
        var targets = new PartToggleValueSelector[radiators];
        for (int i = 0; i < radiators; i++)
        {
            var src = New<PartToggleValueSelector>();
            var smoothed = New<PartSmoothedValue>();
            PartComponentRulesField.SetValue(smoothed, radRules);
            smoothed._valueSource = src;

            var netVal = New<PartNetworkValue>();
            netVal._valueSource = smoothed;
            netVal.OnNetworkRegistered();

            AddQueryEntry(query, netVal);
            rads[i] = smoothed;
            targets[i] = src;
        }

        var rxRules = New<PartNetworkValueReceiverRules>();
        rxRules.Mode = MultiValueMode.Average;
        var colorRules = New<PartValueColorRules>();
        colorRules.Default = Color.White;

        var pipeList = new Pipe[pipes];
        for (int i = 0; i < pipes; i++)
        {
            Part part = New<Part>();
            SetPartShip(part, ship);

            var rx = New<PartNetworkValueReceiver>();
            PartComponentRulesField.SetValue(rx, rxRules);
            PartComponentPartField.SetValue(rx, part);
            rx._subnetworkValues = query;
            query.ValueChanged += ReceiverOnChangedMethod.CreateDelegate<EventHandler<EventArgs>>(rx);

            var color = New<PartValueColor>();
            PartComponentRulesField.SetValue(color, colorRules);
            PartComponentPartField.SetValue(color, part);
            color._alphaValue = rx;
            color._needsRefresh = true;
            rx.ValueChanged += ValueColorOnChangedMethod.CreateDelegate<EventHandler<EventArgs>>(color);

            object visual;
            if ((i & 1) == 0)
            {
                var gfx = New<PartGraphics>();
                PartComponentPartField.SetValue(gfx, part);
                gfx._getColorFrom = color;
                color.ColorChanged += PartGraphicsOnColorChangedMethod.CreateDelegate<EventHandler<EventArgs>>(gfx);
                visual = gfx;
            }
            else
            {
                var blend = New<PartToggledBlendSprites>();
                PartComponentPartField.SetValue(blend, part);
                blend._getColorFrom = color;
                color.ColorChanged += BlendSpritesOnColorChangedMethod.CreateDelegate<EventHandler<EventArgs>>(blend);
                visual = blend;
            }
            pipeList[i] = new Pipe(part, rx, color, visual);
        }

        return new ThermalSubnetwork(cache, query, rads, targets, pipeList);
    }

    private static void AddQueryEntry(SubnetworkValueQueryResult<Part, PartComponent> query, IPartNetworkValue source)
    {
        MethodInfo onAddition = typeof(SubnetworkValueQueryResult<Part, PartComponent>).GetMethod("OnAddition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var data = (NetworkValueData)onAddition.Invoke(query, [source])!;
        int index = query._data.Count;
        query._data.Add(data);
        query._dataIndices.Add(source, index);
    }

    private static void SetTargets(ThermalSubnetwork net, float[] values)
    {
        MethodInfo setVal = AccessTools.PropertySetter(typeof(PartToggleValueSelector), "Value");
        for (int i = 0; i < values.Length; i++) setVal.Invoke(net.Targets[i], [values[i]]);
    }

    private static void InvokeUpdate(PartSmoothedValue.SmoothedValueManager manager, float dt) =>
        ManagerUpdateMethod.Invoke(manager, [CreateSceneRoot(dt)]);

    private static SceneRoot CreateSceneRoot(float dt)
    {
        var root = New<SceneRoot>();
        var clock = new Clock();
        AccessTools.Field(typeof(Clock), "<DeltaTime>k__BackingField").SetValue(clock, (Time)dt);
        AccessTools.Field(typeof(SceneRoot), "<Clock>k__BackingField").SetValue(root, clock);
        return root;
    }

    private static PartSmoothedValue.SmoothedValueManager CreateManager(Ship ship)
    {
        var manager = New<PartSmoothedValue.SmoothedValueManager>();
        ShipComponentShipField.SetValue(manager, ship);
        AccessTools.Field(typeof(PartSmoothedValue.SmoothedValueManager), "_nonDeterministicValues").SetValue(manager, new List<PartSmoothedValue>());
        AccessTools.Field(typeof(PartSmoothedValue.SmoothedValueManager), "_deterministicValues").SetValue(manager, new List<PartSmoothedValue>());
        return manager;
    }

    private static void SetPartShip(Part part, Ship ship) => part.p_ship = ship;

    private static Ship CreateShip()
    {
        var renderer = New<ShipRenderer>();
        renderer._drawFields = new SceneComponent.DrawFields(false);
        Ship ship = New<Ship>();
        ShipRendererField.SetValue(ship, renderer);
        return ship;
    }

    private static T New<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    private sealed class FakeNetworkValue(float initial) : IPartNetworkValue
    {
        private float _value = initial;
        public float Value => _value;
        public IEnumerable<ID<PartNetworkCategory>>? Categories => null;
        public event EventHandler<EventArgs>? ValueChanged { add { } remove { } }
        public void Set(float next) => _value = next;
    }
}
