using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Cosmoteer;
using Cosmoteer.Crew;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Crew.Jobs;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Colliders;
using Cosmoteer.Ships.Parts.Defenses;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Simulation;
using Halfling.Geometry;
using Halfling.Physics2D.Dynamics;
using HarmonyLib;
using Xunit;

namespace UnofficialPatch.Tests;

[Collection(nameof(WeaponSightsAllocTests))]
public sealed class WeaponSightsAllocTests
{
    private const string TestId = "morgott.unofficialpatch.tests.weaponsightsalloc";

    [Fact]
    public void KillSwitchIsOnlyZero()
    {
        Assert.False(WeaponSightsAlloc.IsRequested("0"));
        Assert.True(WeaponSightsAlloc.IsRequested(null));
        Assert.True(WeaponSightsAlloc.IsRequested("1"));
        Assert.Equal(4, WeaponSightsAlloc.Patches.Length);
        Assert.All(WeaponSightsAlloc.Patches, p =>
        {
            Assert.False(SharedGenericRetarget.IsShared(p.Target));
            Assert.Empty(Patcher.FindR2RInliners(p.Target));
        });
    }

    [Fact]
    public void TranspilersMatchRealGameIl()
    {
        List<CodeInstruction> fixedCode = WeaponSightsAlloc.FixedSights.Transpiler(
            PatchProcessor.GetOriginalInstructions(WeaponSightsAlloc.FixedSights.Target)).ToList();
        Assert.Equal(8, fixedCode.Count);
        Assert.Equal(OpCodes.Call, fixedCode[^2].opcode);
        Assert.Equal(nameof(WeaponSightsAlloc.FixedSights.Run), ((MethodInfo)fixedCode[^2].operand).Name);
        Assert.Equal(OpCodes.Ret, fixedCode[^1].opcode);

        List<CodeInstruction> turretAcquireCode = WeaponSightsAlloc.TurretAcquire.Transpiler(
            PatchProcessor.GetOriginalInstructions(WeaponSightsAlloc.TurretAcquire.Target)).ToList();
        Assert.Equal(9, turretAcquireCode.Count);
        Assert.Equal(OpCodes.Call, turretAcquireCode[^2].opcode);
        Assert.Equal(nameof(WeaponSightsAlloc.TurretAcquire.Run), ((MethodInfo)turretAcquireCode[^2].operand).Name);
        Assert.Equal(OpCodes.Ret, turretAcquireCode[^1].opcode);

        List<CodeInstruction> turretValidOrig = PatchProcessor.GetOriginalInstructions(WeaponSightsAlloc.TurretSalvageCheck.Target);
        List<CodeInstruction> turretValidCode = WeaponSightsAlloc.TurretSalvageCheck.Transpiler(turretValidOrig).ToList();
        Assert.Equal(turretValidOrig.Count, turretValidCode.Count);
        Assert.DoesNotContain(turretValidCode, ci => ci.Calls(WeaponSightsAlloc.HasSalvageJobMethod));
        Assert.Contains(turretValidCode, ci => ci.Calls(AccessTools.Method(typeof(WeaponSightsAlloc), nameof(WeaponSightsAlloc.HasAlliedSalvageJob))));
        Assert.True(turretValidCode.Count(ci => ci.opcode == OpCodes.Newobj) < turretValidOrig.Count(ci => ci.opcode == OpCodes.Newobj));

        List<CodeInstruction> beamCode = WeaponSightsAlloc.BeamSecondary.Transpiler(
            PatchProcessor.GetOriginalInstructions(WeaponSightsAlloc.BeamSecondary.Target)).ToList();
        Assert.Equal(6, beamCode.Count);
        Assert.Equal(OpCodes.Call, beamCode[^2].opcode);
        Assert.Equal(nameof(WeaponSightsAlloc.BeamSecondary.Run), ((MethodInfo)beamCode[^2].operand).Name);
        Assert.Equal(OpCodes.Ret, beamCode[^1].opcode);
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

        Assert.Throws<InvalidOperationException>(() => WeaponSightsAlloc.FixedSights.Transpiler(Mutated(WeaponSightsAlloc.FixedSights.Target)).ToList());
        Assert.Throws<InvalidOperationException>(() => WeaponSightsAlloc.TurretAcquire.Transpiler(Mutated(WeaponSightsAlloc.TurretAcquire.Target)).ToList());
        Assert.Throws<InvalidOperationException>(() => WeaponSightsAlloc.TurretSalvageCheck.Transpiler(Mutated(WeaponSightsAlloc.TurretSalvageCheck.Target)).ToList());
        Assert.Throws<InvalidOperationException>(() => WeaponSightsAlloc.BeamSecondary.Transpiler(Mutated(WeaponSightsAlloc.BeamSecondary.Target)).ToList());
    }

    [Fact]
    public void HasAlliedSalvageJobMatchesVanillaAndAllocatesNothing()
    {
        var stubs = new Harmony(TestId + ".salvage");
        var ourShip = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        var allyShip = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        var enemyShip = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        _allies = [ourShip, allyShip];
        stubs.Patch(AccessTools.Method(typeof(Ship), nameof(Ship.IsAlliesWith), [typeof(Ship)]),
            prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(IsAlliesStub)));

        try
        {
            var partNoEntry = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
            var partEmpty = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
            var partInactiveAlly = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
            var partActiveEnemy = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
            var partMixedActiveAlly = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));

            SalvageJob.s_jobsByPart.Add(partEmpty, []);
            SalvageJob.s_jobsByPart.Add(partInactiveAlly, [MakeJob(allyShip, confirmed: false)]);
            SalvageJob.s_jobsByPart.Add(partActiveEnemy, [MakeJob(enemyShip, confirmed: true)]);
            SalvageJob.s_jobsByPart.Add(partMixedActiveAlly, [MakeJob(allyShip, confirmed: false), MakeJob(enemyShip, confirmed: true), MakeJob(allyShip, confirmed: true)]);

            foreach ((Part part, bool expected) in new[]
            {
                (partNoEntry, false),
                (partEmpty, false),
                (partInactiveAlly, false),
                (partActiveEnemy, false),
                (partMixedActiveAlly, true),
            })
            {
                bool vanilla = SalvageJob.HasSalvageJob(part, sj => sj.Ship!.IsAlliesWith(ourShip), activeOnly: true);
                bool ours = WeaponSightsAlloc.HasAlliedSalvageJob(part, ourShip);
                Assert.Equal(expected, vanilla);
                Assert.Equal(vanilla, ours);
            }

            // Warm zero-allocation check on both miss and hit paths (past Tier0->Tier1 promotion).
            for (int i = 0; i < 64; i++)
            {
                _ = WeaponSightsAlloc.HasAlliedSalvageJob(partNoEntry, ourShip);
                _ = WeaponSightsAlloc.HasAlliedSalvageJob(partMixedActiveAlly, ourShip);
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10_000; i++)
            {
                _ = WeaponSightsAlloc.HasAlliedSalvageJob(partNoEntry, ourShip);
                _ = WeaponSightsAlloc.HasAlliedSalvageJob(partMixedActiveAlly, ourShip);
            }
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 256);
        }
        finally
        {
            _allies = null;
            stubs.UnpatchAll(TestId + ".salvage");
        }
    }

    /// <summary>
    /// Verifies unboxed secondary raycast preserves exact acceptance/rejection precedence (a closer rejected fixture must
    /// NOT clobber a farther accepted fixture's HitObject), handles shield/crew/ship/exception paths, and allocates 0 bytes.
    /// </summary>
    [Fact]
    public void BeamSecondaryRaycastPreservesHitRejectionAndBoxesNothing()
    {
        var stubs = new Harmony(TestId + ".beam");
        MethodInfo rayCastFirstBool = typeof(PhysicsExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(PhysicsExtensions.RayCastFirst)
                && m.GetParameters() is [var w, .., var cond]
                && w.ParameterType == typeof(World)
                && cond.ParameterType == typeof(Func<Fixture, Vector2, bool>));

        stubs.Patch(rayCastFirstBool, prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(RayCastFirstStub)));
        stubs.Patch(AccessTools.Method(typeof(Emitter), "GetShipTarget", [typeof(bool)]), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(NullShipTarget)));
        stubs.Patch(AccessTools.Method(typeof(BeamEmitter), "IsShipHitValid"), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(AlwaysTrue)));
        stubs.Patch(AccessTools.Method(typeof(EffectFilter), nameof(EffectFilter.ValidateHitShield)), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(ShieldFilterStub)));
        stubs.Patch(AccessTools.Method(typeof(ArcShield), nameof(ArcShield.ValidateShieldHit)), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(AlwaysTrue)));
        stubs.Patch(AccessTools.Method(typeof(EffectFilter), nameof(EffectFilter.ValidateHitCrew)), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(CrewFilterStub)));
        stubs.Patch(AccessTools.Method(typeof(EffectFilter), nameof(EffectFilter.ValidateHitShip)), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(AlwaysTrue)));
        stubs.Patch(AccessTools.Method(typeof(EffectFilter), nameof(EffectFilter.ValidateHitPart)), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(PartFilterStub)));
        stubs.Patch(AccessTools.Method(typeof(ShipPhysics), nameof(ShipPhysics.GetContactPart)), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(ContactPartStub)));

        try
        {
            BeamEmitter beam = MakeBeamEmitter();
            var acceptedShield = (ArcShield)RuntimeHelpers.GetUninitializedObject(typeof(ArcShield));
            var rejectedCrew = (SpaceCrew)RuntimeHelpers.GetUninitializedObject(typeof(SpaceCrew));
            var acceptedCrew = (SpaceCrew)RuntimeHelpers.GetUninitializedObject(typeof(SpaceCrew));
            var ship = MakeShipWithPhysics();
            var acceptedPart = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
            var rejectedPart = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
            var collider = (BaseCollider)RuntimeHelpers.GetUninitializedObject(typeof(CircleCollider));

            Fixture shieldFixture = MakeFixture(bodyUserData: ship, fixtureUserData: acceptedShield);
            Fixture rejectedCrewFixture = MakeFixture(bodyUserData: rejectedCrew, fixtureUserData: null);
            Fixture acceptedCrewFixture = MakeFixture(bodyUserData: acceptedCrew, fixtureUserData: null);
            Fixture shipFixture = MakeFixture(bodyUserData: ship, fixtureUserData: null);
            Fixture unknownFixture = MakeFixture(bodyUserData: new object(), fixtureUserData: null);

            _acceptedShield = acceptedShield;
            _acceptedCrew = acceptedCrew;
            _acceptedPart = acceptedPart;
            _contactPart = rejectedPart;
            _contactCollider = collider;

            // Case 1: Shield accepted first, then closer rejected crew & closer rejected ship part -> shield HitObject preserved.
            _rayFixtures = [shieldFixture, rejectedCrewFixture, shipFixture];
            BeamEmitter.RaycastHitInfo info = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Same(shieldFixture, info.HitResult.Fixture);
            Assert.Same(acceptedShield, info.HitObject.Shield);
            Assert.Null(info.HitObject.Part);
            Assert.Null(info.HitObject.Crew);

            // Case 2: Rejected crew only -> null fixture, default HitObject, 0 bytes allocated (no default(HitObject) boxing!).
            _rayFixtures = [rejectedCrewFixture];
            info = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Null(info.HitResult.Fixture);
            Assert.False(info.HitObject.HasObject());

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5_000; i++)
                _ = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

            // Case 3: Shield accepted, then closer ship part accepted -> ship part + collider win, 0 bytes allocated.
            _contactPart = acceptedPart;
            _rayFixtures = [shieldFixture, shipFixture];
            info = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Same(shipFixture, info.HitResult.Fixture);
            Assert.Same(acceptedPart, info.HitObject.Part);
            Assert.Same(collider, info.HitObject.Collider);
            Assert.Null(info.HitObject.Shield);

            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5_000; i++)
                _ = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

            // Case 4: Accepted crew -> crew HitObject returned.
            _rayFixtures = [acceptedCrewFixture];
            info = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Same(acceptedCrewFixture, info.HitResult.Fixture);
            Assert.Same(acceptedCrew, info.HitObject.Crew);

            // Case 5: Unknown body UserData throws NotSupportedException and restores ThreadStatic state cleanly.
            _rayFixtures = [unknownFixture];
            Assert.Throws<NotSupportedException>(() => WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f));
            _rayFixtures = [];
            info = WeaponSightsAlloc.BeamSecondary.Run(beam, Vector2.Zero, new Vector2(10f, 0f), 0.5f);
            Assert.Null(info.HitResult.Fixture);
            Assert.False(info.HitObject.HasObject());
        }
        finally
        {
            _rayFixtures = null;
            _acceptedShield = null;
            _acceptedCrew = null;
            _acceptedPart = null;
            _contactPart = null;
            _contactCollider = null;
            stubs.UnpatchAll(TestId + ".beam");
        }
    }

    [Fact]
    public void FixedAndTurretShipRaycastFilterByShipAndAllocateNothing()
    {
        var stubs = new Harmony(TestId + ".shipray");
        MethodInfo rayCastFirstBool = typeof(PhysicsExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(PhysicsExtensions.RayCastFirst)
                && m.GetParameters() is [var w, .., var cond]
                && w.ParameterType == typeof(World)
                && cond.ParameterType == typeof(Func<Fixture, Vector2, bool>));

        stubs.Patch(rayCastFirstBool, prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(RayCastFirstStub)));
        stubs.Patch(AccessTools.Method(typeof(Weapon), "RaycastForTarget"), prefix: new HarmonyMethod(typeof(WeaponSightsAllocTests), nameof(RecordRaycastForTarget)));

        try
        {
            var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
            var targetShip = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
            var otherShip = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
            Fixture otherFixture = MakeFixture(otherShip, null);
            Fixture targetFixture = MakeFixture(targetShip, null);

            var fixedWeapon = (FixedWeapon)RuntimeHelpers.GetUninitializedObject(typeof(FixedWeapon));
            AttachComponent(fixedWeapon, MakeShip(sim));
            var turretWeapon = (TurretWeapon)RuntimeHelpers.GetUninitializedObject(typeof(TurretWeapon));
            AttachComponent(turretWeapon, MakeShip(sim));

            _rayFixtures = [otherFixture, targetFixture];
            _lastIncludeStructure = null;
            Fixture? f1 = WeaponSightsAlloc.FixedShipRaycast(fixedWeapon, targetShip, Vector2.Zero, new Vector2(1f, 0f), 0.001f, out _);
            Assert.Same(targetFixture, f1);
            Assert.Equal(false, _lastIncludeStructure);

            _lastIncludeStructure = null;
            Fixture? f2 = WeaponSightsAlloc.TurretShipRaycast(turretWeapon, targetShip, includeStructure: true, Vector2.Zero, new Vector2(1f, 0f), out _);
            Assert.Same(targetFixture, f2);
            Assert.Equal(true, _lastIncludeStructure);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5_000; i++)
            {
                _ = WeaponSightsAlloc.FixedShipRaycast(fixedWeapon, targetShip, Vector2.Zero, new Vector2(1f, 0f), 0.001f, out _);
                _ = WeaponSightsAlloc.TurretShipRaycast(turretWeapon, targetShip, includeStructure: false, Vector2.Zero, new Vector2(1f, 0f), out _);
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally
        {
            _rayFixtures = null;
            _lastIncludeStructure = null;
            stubs.UnpatchAll(TestId + ".shipray");
        }
    }

    private static SalvageJob MakeJob(Ship owner, bool confirmed)
    {
        var job = (SalvageJob)RuntimeHelpers.GetUninitializedObject(typeof(SalvageJob));
        AccessTools.Field(typeof(Job), "<Ship>k__BackingField").SetValue(job, owner);
        AccessTools.Field(typeof(SalvageJob), "<Enabled>k__BackingField").SetValue(job, new MPValue<bool>(confirmed));
        return job;
    }

    private static BeamEmitter MakeBeamEmitter()
    {
        var beam = (BeamEmitter)RuntimeHelpers.GetUninitializedObject(typeof(BeamEmitter));
        var rules = (BeamEmitterRules)RuntimeHelpers.GetUninitializedObject(typeof(BeamEmitterRules));
        var filter = (EffectFilter)RuntimeHelpers.GetUninitializedObject(typeof(EffectFilter));
        filter.OperationalHealth = true;
        filter.Shields = true;
        filter.Crew = true;
        AccessTools.Field(typeof(BeamEmitterRules), nameof(BeamEmitterRules.SecondaryFilter))!.SetValue(rules, filter);
        var sim = (SimRoot)RuntimeHelpers.GetUninitializedObject(typeof(SimRoot));
        AccessTools.Field(typeof(SimRoot), "_sourcePlayerStack")!.SetValue(sim, new Stack<ActionSourcePlayer?>());
        Ship ship = MakeShip(sim);
        AccessTools.Field(typeof(PartComponent), "<Rules>k__BackingField")!.SetValue(beam, rules);
        AttachComponent(beam, ship);
        return beam;
    }

    private static Ship MakeShip(SimRoot sim)
    {
        Ship ship = MakeShipWithPhysics();
        var meta = (ShipMetadata)RuntimeHelpers.GetUninitializedObject(typeof(ShipMetadata));
        AccessTools.Field(typeof(Ship), "<Metadata>k__BackingField")!.SetValue(ship, meta);
        AccessTools.Field(typeof(Halfling.Scene2D.SceneNode), "_root")!.SetValue(ship, sim);
        return ship;
    }

    private static void AttachComponent(PartComponent component, Ship ship)
    {
        var part = (Part)RuntimeHelpers.GetUninitializedObject(typeof(Part));
        AccessTools.Field(typeof(CommonBasePart), "p_ship")!.SetValue(part, ship);
        AccessTools.Field(typeof(PartComponent), "<Part>k__BackingField")!.SetValue(component, part);
    }

    private static Ship MakeShipWithPhysics()
    {
        var ship = (Ship)RuntimeHelpers.GetUninitializedObject(typeof(Ship));
        var physics = (ShipPhysics)RuntimeHelpers.GetUninitializedObject(typeof(ShipPhysics));
        AccessTools.Field(typeof(Ship), "<Physics>k__BackingField")!.SetValue(ship, physics);
        return ship;
    }

    private static Fixture MakeFixture(object bodyUserData, object? fixtureUserData)
    {
        var body = (Body)RuntimeHelpers.GetUninitializedObject(typeof(Body));
        body.UserData = bodyUserData;
        var fixture = (Fixture)RuntimeHelpers.GetUninitializedObject(typeof(Fixture));
        AccessTools.Field(typeof(Fixture), "<Body>k__BackingField")?.SetValue(fixture, body);
        fixture.UserData = fixtureUserData;
        return fixture;
    }

    [ThreadStatic] private static HashSet<Ship>? _allies;
    [ThreadStatic] private static Fixture[]? _rayFixtures;
    [ThreadStatic] private static ArcShield? _acceptedShield;
    [ThreadStatic] private static SpaceCrew? _acceptedCrew;
    [ThreadStatic] private static Part? _acceptedPart;
    [ThreadStatic] private static Part? _contactPart;
    [ThreadStatic] private static BaseCollider? _contactCollider;
    [ThreadStatic] private static bool? _lastIncludeStructure;

    public static bool IsAlliesStub(Ship __instance, Ship ship, ref bool __result)
    {
        __result = _allies != null && _allies.Contains(__instance) && _allies.Contains(ship);
        return false;
    }

    public static bool RayCastFirstStub(
        out Vector2 hitPoint,
        out Vector2 hitNormal,
        Func<Fixture, Vector2, bool>? condition,
        ref Fixture? __result)
    {
        hitPoint = Vector2.Zero;
        hitNormal = new Vector2(1f, 0f);
        __result = null;
        if (_rayFixtures == null) return false;
        foreach (Fixture f in _rayFixtures)
        {
            if (condition == null || condition(f, Vector2.Zero))
                __result = f;
        }
        return false;
    }

    public static bool NullShipTarget(ref Ship? __result)
    {
        __result = null;
        return false;
    }

    public static bool AlwaysTrue(ref bool __result)
    {
        __result = true;
        return false;
    }

    public static bool ShieldFilterStub(ArcShield? hitShield, ref bool __result)
    {
        __result = ReferenceEquals(hitShield, _acceptedShield);
        return false;
    }

    public static bool CrewFilterStub(SpaceCrew? hitCrew, ref bool __result)
    {
        __result = ReferenceEquals(hitCrew, _acceptedCrew);
        return false;
    }

    public static bool PartFilterStub(Part? hitPart, ref bool __result)
    {
        __result = ReferenceEquals(hitPart, _acceptedPart);
        return false;
    }

    public static bool ContactPartStub(out BaseCollider? hitCollider, ref Part? __result)
    {
        hitCollider = _contactCollider;
        __result = _contactPart;
        return false;
    }

    public static bool RecordRaycastForTarget(bool checkForStructure, ref bool __result)
    {
        _lastIncludeStructure = checkForStructure;
        __result = true;
        return false;
    }
}
