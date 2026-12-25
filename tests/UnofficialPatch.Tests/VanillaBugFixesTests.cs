using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Simulation.MediaEffects;
using Halfling.Geometry;
using Halfling.Physics2D.Dynamics;
using Halfling.Scene2D;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection(nameof(BoundingPointsTests))]
public sealed class VanillaBugFixesTests
{
    private const string TestId = "morgott.unofficialpatch.tests.vanillabugfixes";

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(VanillaBugFixes.IsRequested("0"));
        Assert.True(VanillaBugFixes.IsRequested(null));
        Assert.True(VanillaBugFixes.IsRequested("1"));
        Assert.Equal(6, VanillaBugFixes.Patches.Length);
    }

    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        Assert.NotEmpty(VanillaBugFixes.TestPointFirstHook.Transpiler(PatchProcessor.GetOriginalInstructions(VanillaBugFixes.TestPointFirstTarget)));
        Assert.NotEmpty(VanillaBugFixes.RayCastFirstHook.Transpiler(PatchProcessor.GetOriginalInstructions(VanillaBugFixes.RayCastFirstTarget)));
        Assert.NotEmpty(VanillaBugFixes.RayCastFirstDataHook.Transpiler(PatchProcessor.GetOriginalInstructions(VanillaBugFixes.RayCastFirstDataTarget)));
        Assert.NotEmpty(VanillaBugFixes.TitleScreenPushedHook.Transpiler(PatchProcessor.GetOriginalInstructions(VanillaBugFixes.TitleScreenPushedTarget)));

        List<CodeInstruction> resetCode = VanillaBugFixes.EffectAnchorResetHook.Transpiler(PatchProcessor.GetOriginalInstructions(VanillaBugFixes.EffectAnchorResetTarget)).ToList();
        Assert.Equal(1, resetCode.Count(ci => ci.Calls(AccessTools.Method(typeof(VanillaBugFixes), nameof(VanillaBugFixes.SetAnchorTarget)))));

        List<CodeInstruction> clearOrig = PatchProcessor.GetOriginalInstructions(VanillaBugFixes.EffectAnchorClearTarget);
        List<CodeInstruction> clearCode = VanillaBugFixes.EffectAnchorClearHook.Transpiler(PatchProcessor.GetOriginalInstructions(VanillaBugFixes.EffectAnchorClearTarget)).ToList();
        Assert.Equal(clearOrig.Count, clearCode.Count);

        Assert.False(SharedGenericRetarget.IsShared(VanillaBugFixes.TestPointFirstTarget));
        Assert.False(SharedGenericRetarget.IsShared(VanillaBugFixes.RayCastFirstTarget));
        Assert.False(SharedGenericRetarget.IsShared(VanillaBugFixes.RayCastFirstDataTarget));
        Assert.False(SharedGenericRetarget.IsShared(VanillaBugFixes.TitleScreenPushedTarget));
        Assert.False(SharedGenericRetarget.IsShared(VanillaBugFixes.EffectAnchorResetTarget));
        Assert.False(SharedGenericRetarget.IsShared(VanillaBugFixes.EffectAnchorClearTarget));
    }

    [Fact]
    public void TranspilersRejectChangedIl()
    {
        static List<CodeInstruction> Mutated(MethodBase target)
        {
            List<CodeInstruction> code = PatchProcessor.GetOriginalInstructions(target);
            code.Insert(0, new CodeInstruction(OpCodes.Nop));
            return code;
        }

        Assert.Throws<InvalidOperationException>(() => VanillaBugFixes.TestPointFirstHook.Transpiler(Mutated(VanillaBugFixes.TestPointFirstTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => VanillaBugFixes.RayCastFirstHook.Transpiler(Mutated(VanillaBugFixes.RayCastFirstTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => VanillaBugFixes.RayCastFirstDataHook.Transpiler(Mutated(VanillaBugFixes.RayCastFirstDataTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => VanillaBugFixes.TitleScreenPushedHook.Transpiler(Mutated(VanillaBugFixes.TitleScreenPushedTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => VanillaBugFixes.EffectAnchorResetHook.Transpiler(Mutated(VanillaBugFixes.EffectAnchorResetTarget)).ToList());
        Assert.Throws<InvalidOperationException>(() => VanillaBugFixes.EffectAnchorClearHook.Transpiler(Mutated(VanillaBugFixes.EffectAnchorClearTarget)).ToList());
    }

    /// <summary>
    /// Regression for PhysicsExtensions.RayCastFirst (bool overload): when a first hit is accepted and a second hit's
    /// callback throws, the finalizer clears s_hitFixture / s_hitPoint / s_hitNormal / s_condition so a subsequent miss
    /// never returns the stale fixture.
    /// </summary>
    [Fact]
    public void RayCastFirstBoolClearsThreadStaticStateOnExceptionAfterHit()
    {
        var world = new World();
        // Two overlapping circles at the exact same ray fraction ensure both callbacks fire regardless of broadphase order.
        _ = world.CreateCircle(2f, 1f, new System.Numerics.Vector2(5f, 0f));
        _ = world.CreateCircle(2f, 1f, new System.Numerics.Vector2(5f, 0f));

        var harmony = new Harmony(TestId + ".raycastbool");
        try
        {
            harmony.Patch(VanillaBugFixes.RayCastFirstTarget,
                transpiler: new HarmonyMethod(typeof(VanillaBugFixes.RayCastFirstHook), nameof(VanillaBugFixes.RayCastFirstHook.Transpiler)),
                finalizer: new HarmonyMethod(typeof(VanillaBugFixes.RayCastFirstHook), nameof(VanillaBugFixes.RayCastFirstHook.Finalizer)));

            int calls = 0;
            Assert.Throws<InvalidOperationException>(() =>
                world.RayCastFirst(new Vector2(0f, 0f), new Vector2(10f, 0f), out _, out _,
                    condition: (_, _) => ++calls == 1 ? true : throw new InvalidOperationException("boom")));
            Assert.Equal(2, calls);
            Assert.Null(PhysicsExtensions.s_condition);
            Assert.Null(PhysicsExtensions.s_hitFixture);
            Assert.Equal(Vector2.Zero, PhysicsExtensions.s_hitPoint);
            Assert.Equal(Vector2.Zero, PhysicsExtensions.s_hitNormal);

            // Subsequent miss must return null (never the stale fixture from the first hit before the throw).
            Fixture? miss = world.RayCastFirst(new Vector2(0f, 20f), new Vector2(10f, 20f), out Vector2 missPoint, out Vector2 missNormal);
            Assert.Null(miss);
            Assert.Equal(Vector2.Zero, missPoint);
            Assert.Equal(Vector2.Zero, missNormal);
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".raycastbool");
        }
    }

    /// <summary>RayCastFirst(data) and TestPointFirst clear all ThreadStatic fields after hit, miss, and exceptions.</summary>
    [Fact]
    public void PhysicsExtensionsClearThreadStaticStateOnHitMissAndException()
    {
        var world = new World();
        Body body = world.CreateCircle(2f, 1f, new System.Numerics.Vector2(5f, 0f));
        Fixture targetFixture = body.FixtureList[0];

        var harmony = new Harmony(TestId + ".physics");
        try
        {
            harmony.Patch(VanillaBugFixes.TestPointFirstTarget,
                transpiler: new HarmonyMethod(typeof(VanillaBugFixes.TestPointFirstHook), nameof(VanillaBugFixes.TestPointFirstHook.Transpiler)),
                finalizer: new HarmonyMethod(typeof(VanillaBugFixes.TestPointFirstHook), nameof(VanillaBugFixes.TestPointFirstHook.Finalizer)));
            harmony.Patch(VanillaBugFixes.RayCastFirstDataTarget,
                transpiler: new HarmonyMethod(typeof(VanillaBugFixes.RayCastFirstDataHook), nameof(VanillaBugFixes.RayCastFirstDataHook.Transpiler)),
                finalizer: new HarmonyMethod(typeof(VanillaBugFixes.RayCastFirstDataHook), nameof(VanillaBugFixes.RayCastFirstDataHook.Finalizer)));

            object payload = new();
            // 1. Hit with custom data -> returns (fixture, payload) and clears s_dataCondition + s_hitData.
            (Fixture? hitFix, object? hitData) = world.RayCastFirst(
                new Vector2(0f, 0f), new Vector2(10f, 0f), out _, out _,
                (_, _) => (true, payload));
            Assert.Same(targetFixture, hitFix);
            Assert.Same(payload, hitData);
            Assert.Null(PhysicsExtensions.s_dataCondition);
            Assert.Null(PhysicsExtensions.s_hitData);

            // 2. Subsequent miss must return (null, null), NEVER stale payload!
            (Fixture? missFix, object? missData) = world.RayCastFirst(
                new Vector2(0f, 20f), new Vector2(10f, 20f), out _, out _,
                (_, _) => (true, new object()));
            Assert.Null(missFix);
            Assert.Null(missData);
            Assert.Null(PhysicsExtensions.s_dataCondition);
            Assert.Null(PhysicsExtensions.s_hitData);

            // 3. Throwing condition still clears s_dataCondition and s_hitData.
            Assert.Throws<InvalidOperationException>(() =>
                world.RayCastFirst(new Vector2(0f, 0f), new Vector2(10f, 0f), out _, out _,
                    (_, _) => throw new InvalidOperationException("boom")));
            Assert.Null(PhysicsExtensions.s_dataCondition);
            Assert.Null(PhysicsExtensions.s_hitData);
            Assert.Null(PhysicsExtensions.s_hitFixture);

            // 4. TestPointFirst clears s_condition, s_hitFixture, s_hitPoint after hit, miss, and throw.
            Fixture? ptHit = world.TestPointFirst(new Vector2(5f, 0f), condition: (_, _) => true);
            Assert.Same(targetFixture, ptHit);
            Assert.Null(PhysicsExtensions.s_condition);
            Assert.Null(PhysicsExtensions.s_hitFixture);
            Assert.Equal(Vector2.Zero, PhysicsExtensions.s_hitPoint);

            Assert.Throws<InvalidOperationException>(() =>
                world.TestPointFirst(new Vector2(5f, 0f), condition: (_, _) => throw new InvalidOperationException("boom")));
            Assert.Null(PhysicsExtensions.s_condition);
            Assert.Null(PhysicsExtensions.s_hitFixture);
            Assert.Equal(Vector2.Zero, PhysicsExtensions.s_hitPoint);
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".physics");
        }
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, true)]
    [InlineData(0, 1, true)]
    [InlineData(3, 2, true)]
    public void TitleScreenNewsRefreshCondition(int articles, int alerts, bool expected) =>
        Assert.Equal(expected, VanillaBugFixes.ShouldRefreshNews(articles, alerts));

    /// <summary>Patched EffectAnchor.Reset / Clear reuses the single WeakReference instance via SetTarget.</summary>
    [Fact]
    public void EffectAnchorReusesWeakReferenceAcrossResetAndClear()
    {
        var harmony = new Harmony(TestId + ".anchor");
        try
        {
            harmony.Patch(VanillaBugFixes.EffectAnchorResetTarget,
                transpiler: new HarmonyMethod(typeof(VanillaBugFixes.EffectAnchorResetHook), nameof(VanillaBugFixes.EffectAnchorResetHook.Transpiler)));
            harmony.Patch(VanillaBugFixes.EffectAnchorClearTarget,
                transpiler: new HarmonyMethod(typeof(VanillaBugFixes.EffectAnchorClearHook), nameof(VanillaBugFixes.EffectAnchorClearHook.Transpiler)));

            var effectAnchor = (MultiMediaEffectNode.EffectAnchor)RuntimeHelpers.GetUninitializedObject(typeof(MultiMediaEffectNode.EffectAnchor));
            var target1 = new DummyAnchor();
            var target2 = new DummyAnchor();

            effectAnchor.Reset(target1);
            WeakReference<IEffectAnchor?>? firstRef = effectAnchor._anchor;
            Assert.NotNull(firstRef);
            Assert.True(firstRef!.TryGetTarget(out IEffectAnchor? got1));
            Assert.Same(target1, got1);

            effectAnchor.Clear();
            Assert.Same(firstRef, effectAnchor._anchor);
            Assert.False(firstRef.TryGetTarget(out _));

            effectAnchor.Reset(target2);
            Assert.Same(firstRef, effectAnchor._anchor);
            Assert.True(firstRef.TryGetTarget(out IEffectAnchor? got2));
            Assert.Same(target2, got2);

            Assert.Throws<ArgumentNullException>(() => effectAnchor.Reset(null!));
        }
        finally
        {
            harmony.UnpatchAll(TestId + ".anchor");
        }
    }

    private sealed class DummyAnchor : IEffectAnchor
    {
        public float? RoofOpacity => null;
        public float IntensityDampenFactor => 1f;
        public bool ExistsInScene(SceneRoot root) => true;
        public Vector2 GetWorldLocation(Vector2 locOffset) => locOffset;
        public Direction GetWorldRotation(Angle rotOffset) => Direction.Zero;
        public Vector2 GetLinearVelocityFromWorldPoint(Vector2 worldPoint) => Vector2.Zero;
    }
}
