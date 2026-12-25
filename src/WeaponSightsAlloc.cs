using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Cosmoteer;
using Cosmoteer.Crew;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Commands;
using Cosmoteer.Ships.Crew.Jobs;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Colliders;
using Cosmoteer.Ships.Parts.Defenses;
using Cosmoteer.Ships.Parts.Logic;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Simulation;
using Halfling;
using Halfling.Geometry;
using Halfling.Physics2D.Dynamics;
using Halfling.Pooling;
using Halfling.Random;
using Halfling.Timing;
using HarmonyLib;

namespace UnofficialPatch;

/// <summary>
/// Eliminates steady per-tick closure, delegate and boxing allocations on the weapon targeting and secondary beam raycast
/// hot paths (100% lockstep-identical, zero gameplay/visual change):
/// <list type="bullet">
/// <item><c>FixedWeapon.GetEnemyPartInSights</c>: removes per-call/per-ship display-class closures, raycast delegate
/// allocation and <c>Predicate&lt;SalvageJob&gt;</c> allocation.</item>
/// <item><c>TurretWeapon.TryAcquireShipPartTarget</c> &amp; <c>TurretWeapon.IsTargetValid</c>: removes display-class closure,
/// blocked-LOS raycast delegate allocation and <c>Predicate&lt;SalvageJob&gt;</c> allocation.</item>
/// <item><c>BeamEmitter.DoSecondaryRaycast</c>: removes per-call method-group delegate allocation and <c>HitObject</c>
/// boxing (including rejected <c>SpaceCrew</c> boxing) via a cached delegate and a <c>[ThreadStatic]</c> unboxed slot.</item>
/// </list>
/// Off: <c>UNOFFICIAL_PATCH_WEAPON_SIGHTS_ALLOC=0</c>.
/// </summary>
internal static class WeaponSightsAlloc
{
    internal static readonly bool Requested = IsRequested(Environment.GetEnvironmentVariable("UNOFFICIAL_PATCH_WEAPON_SIGHTS_ALLOC"));
    internal static bool IsRequested(string? value) => value != "0";

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const string HasSalvageJobSha = "EC63617A0E5BE95B3C78EAFDF06CF952F0DB0C3A66543B2168C01DFFFD9A838E";

    internal static readonly MethodInfo HasSalvageJobMethod = typeof(SalvageJob).GetMethod(nameof(SalvageJob.HasSalvageJob), All)
        ?? throw new MissingMethodException(nameof(SalvageJob), nameof(SalvageJob.HasSalvageJob));

    internal static (MethodBase Target, Type Patch)[] Patches => Requested
        ? [
            (FixedSights.Target, typeof(FixedSights)),
            (TurretAcquire.Target, typeof(TurretAcquire)),
            (TurretSalvageCheck.Target, typeof(TurretSalvageCheck)),
            (BeamSecondary.Target, typeof(BeamSecondary)),
        ]
        : [];

    private static void Pin(MethodBase method, string sha256, string label) =>
        _ = Patcher.RequireIl(PatchProcessor.GetOriginalInstructions(method), sha256, label);

    private static MethodInfo RequireMethod(Type type, string name) =>
        type.GetMethod(name, All) ?? throw new MissingMethodException(type.FullName, name);

    /// <summary>Zero-allocation equivalent of <c>SalvageJob.HasSalvageJob(part, sj =&gt; sj.Ship.IsAlliesWith(ship), activeOnly: true)</c>.</summary>
    internal static bool HasAlliedSalvageJob(Part part, Ship ship)
    {
        if (!SalvageJob.s_jobsByPart.TryGetValue(part, out List<SalvageJob>? jobs))
            return false;
        for (int i = 0; i < jobs.Count; i++)
        {
            SalvageJob job = jobs[i];
            if (!job.IsNonActive && job.Ship!.IsAlliesWith(ship))
                return true;
        }
        return false;
    }

    // ---- 1. FixedWeapon.GetEnemyPartInSights ----------------------------------------------------------------------------

    [ThreadStatic] private static FixedWeapon? _fixedWeapon;
    [ThreadStatic] private static Ship? _fixedShip;
    private static readonly Func<Fixture, Vector2, bool> FixedRaycastCondition = FixedShipCondition;

    private static bool FixedShipCondition(Fixture fixture, Vector2 point) =>
        fixture.Body!.UserData == _fixedShip && _fixedWeapon!.RaycastForTarget(fixture, point);

    internal static Fixture? FixedShipRaycast(FixedWeapon weapon, Ship ship, Vector2 start, Vector2 end, float radius, out Vector2 hitPoint)
    {
        FixedWeapon? prevWeapon = _fixedWeapon;
        Ship? prevShip = _fixedShip;
        _fixedWeapon = weapon;
        _fixedShip = ship;
        try
        {
            return weapon.Sim!.PhysicsWorld.RayCastFirst(start, end, out hitPoint, out _, Category.Cat1, radius, FixedRaycastCondition);
        }
        finally
        {
            _fixedWeapon = prevWeapon;
            _fixedShip = prevShip;
        }
    }

    internal static class FixedSights
    {
        private const string MethodSha = "8BB34E531492507B956A997446A44030A0D076E68ED7D1E56401CAABAA1A7D6E";
        private const string ValidateShipSha = "109A2DD8B6294D42227CCC24DB2C4A829FAB60FC497254E67463D1E2AAFF640F";
        private const string ValidatePartSha = "B01143BBFD3BC23A96BC78103F7121DDB9FE029339F0AA9A57A88A8AC30A4796";
        private const string ValidateChainingSha = "A412445EFD91FEB3CA42C4197E7CC01B3054B9207BA1AA7F1DCFF36D98D22A08";
        private const string IsPartInRangeSha = "C9A4968768241DBB1587A46ACCA1AC4078B550F91B4E7AE1BB8F802603FCCE1E";
        private const string RaycastLambdaSha = "7E758B6D5E8BD5A0A30DD38089F7C9614EE3D005F80B2E1C3D8B6721CDCBC164";
        private const string SalvageLambdaSha = "4C377C7E9D9C7D71E970DF2D8594355CCC7A4E25944789AB7C7E4DC6C170B340";

        internal static readonly MethodInfo Target = RequireMethod(typeof(FixedWeapon), "GetEnemyPartInSights");

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, MethodSha, "FixedWeapon.GetEnemyPartInSights");
            Type dc0 = typeof(FixedWeapon).GetNestedType("<>c__DisplayClass16_0", BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new MissingMemberException(nameof(FixedWeapon), "<>c__DisplayClass16_0");
            Type dc2 = typeof(FixedWeapon).GetNestedType("<>c__DisplayClass16_2", BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new MissingMemberException(nameof(FixedWeapon), "<>c__DisplayClass16_2");
            Pin(RequireMethod(dc0, "<GetEnemyPartInSights>g___ValidateShip|0"), ValidateShipSha, "FixedWeapon._ValidateShip");
            Pin(RequireMethod(dc0, "<GetEnemyPartInSights>g___ValidatePart|1"), ValidatePartSha, "FixedWeapon._ValidatePart");
            Pin(RequireMethod(dc0, "<GetEnemyPartInSights>g___ValidateChaining|2"), ValidateChainingSha, "FixedWeapon._ValidateChaining");
            Pin(RequireMethod(dc0, "<GetEnemyPartInSights>g___IsPartInRange|3"), IsPartInRangeSha, "FixedWeapon._IsPartInRange");
            Pin(RequireMethod(dc0, "<GetEnemyPartInSights>b__7"), SalvageLambdaSha, "FixedWeapon.SalvageLambda");
            Pin(RequireMethod(dc2, "<GetEnemyPartInSights>b__5"), RaycastLambdaSha, "FixedWeapon.RaycastLambda");
            Pin(HasSalvageJobMethod, HasSalvageJobSha, "SalvageJob.HasSalvageJob");

            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldarg_3),
                new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
                new CodeInstruction(OpCodes.Ldarg_S, (byte)5),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FixedSights), nameof(Run))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }

        internal static Part? Run(FixedWeapon weapon, out Vector2 worldPoint, bool autoExplicitSelfTarget, bool onlyIfChained, bool updateCaching, bool alreadyWantsToFire)
        {
            if (onlyIfChained && !weapon.Rules.ChainFireToggleComponent.HasValue)
            {
                worldPoint = default;
                return null;
            }
            weapon._getEnemyInSightsCooldown -= weapon.Sim!.FixedUpdater.Interval;
            if (weapon._getEnemyInSightsCooldown > Time.Zero)
            {
                if (!alreadyWantsToFire)
                {
                    IPartComponentToggle? cachedChainFireToggle = weapon._cachedChainFireToggle;
                    bool shouldSearch = cachedChainFireToggle == null
                        ? weapon.Ship!.Weapons.HasNearbyEnemy || weapon.ExplicitTargets.HasConfirmed
                        : cachedChainFireToggle.IsToggleOn;
                    if (!shouldSearch)
                    {
                        worldPoint = default;
                        return null;
                    }
                }
            }
            else
            {
                weapon._getEnemyInSightsCooldown += weapon.Rules.TargetSearchInterval;
            }
            if (updateCaching)
                weapon._cachedChainFireToggle = null;
            ITarget? explicitTarget = weapon.ExplicitTargets.CurConfirmedTarget?.Target;
            if (weapon.Rules.TargetingArc == null)
            {
                Segment worldFireSegment = weapon.GetWorldFireSegment(null, allowStretchedRange: false);
                if (!worldFireSegment.IsValid)
                {
                    worldPoint = default;
                    return null;
                }
                float radius = weapon.GetTargetingEmitter().GetEmittedRadius() ?? 0.001f;
                Fixture? fixture = weapon.Sim.PhysicsWorld.RayCastFirst(
                    worldFireSegment.Point1, worldFireSegment.Point2, out worldPoint, out _, Category.Cat1, radius, weapon._raycastForTarget);
                if (fixture != null)
                {
                    Ship ship = (Ship)fixture.Body!.UserData!;
                    if (autoExplicitSelfTarget && weapon.Rules.AutoExplicitTargetPartsFilter != null)
                    {
                        Part? part = ship.Physics.GetContactPart(fixture, worldPoint, out _);
                        if (part != null && weapon.Rules.ShouldAutoExplicitSelfTarget(weapon.Ship!, part) && part != explicitTarget)
                            EnqueueAutoExplicitSelfTarget(weapon, part);
                    }
                    if (!onlyIfChained && ValidateShip(weapon, ship))
                    {
                        Part? contactPart = ship.Physics.GetContactPart(fixture, worldPoint, out _);
                        if (ValidatePart(weapon, explicitTarget, contactPart))
                            return contactPart;
                    }
                    else if (weapon.Rules.ChainFireToggleComponent.HasValue)
                    {
                        Part? contactPart2 = ship.Physics.GetContactPart(fixture, worldPoint, out _);
                        if (ValidatePart(weapon, explicitTarget, contactPart2) && ValidateChaining(weapon, updateCaching, contactPart2!))
                            return contactPart2;
                    }
                }
                return null;
            }
            Segment worldFireSegment2 = weapon.GetWorldFireSegment(null, allowStretchedRange: false);
            if (!worldFireSegment2.IsValid)
            {
                worldPoint = default;
                return null;
            }
            Segment delayedWorldFireSegment = weapon.GetDelayedWorldFireSegment(worldFireSegment2);
            Sector worldTargetingSector = weapon.GetWorldTargetingSector(null);
            using TempList<Ship> tempList = TempList<Ship>.Alloc();
            Ship? targetShip = explicitTarget?.Ship ?? (weapon.Ship!.Commands.CurConfirmedCommand as IAttackCommand)?.Target;
            bool includeJunk = targetShip?.IsJunk ?? false;
            weapon.Sim.Ships.DetFindIntersectingWith(worldTargetingSector, tempList, approximate: false, includeJunk);
            Part? result = null;
            float bestDistSq = float.PositiveInfinity;
            worldPoint = default;
            for (int i = 0; i < tempList.Count; i++)
            {
                Ship candidate = tempList[i];
                Segment segment;
                if (candidate != weapon.Ship)
                {
                    if (!weapon.GetTargetingEmitter().TryGetAimLocation(candidate, considerDelay: true, out Vector2 aimLoc))
                        continue;
                    Vector2 offset = candidate.DetWorldCenter - aimLoc;
                    Vector2 p1 = delayedWorldFireSegment.Point1 + offset;
                    segment = new Segment(in p1, delayedWorldFireSegment.Point2 + offset);
                }
                else
                {
                    segment = worldFireSegment2;
                }
                float radius2 = weapon.GetTargetingEmitter().GetEmittedRadius() ?? 0.001f;
                Fixture? fixture2 = FixedShipRaycast(weapon, candidate, segment.Point1, segment.Point2, radius2, out Vector2 hitPoint);
                if (fixture2 == null)
                    continue;
                float distSq = hitPoint.DistanceSquaredTo(in segment.Point1);
                if (!(distSq < bestDistSq))
                    continue;
                Part? part2 = candidate.Physics.GetContactPart(fixture2, hitPoint, out _);
                if (part2 != null && autoExplicitSelfTarget && weapon.Rules.ShouldAutoExplicitSelfTarget(weapon.Ship!, part2) && part2 != explicitTarget)
                    EnqueueAutoExplicitSelfTarget(weapon, part2);
                if (ValidatePart(weapon, explicitTarget, part2) && IsPartInRange(weapon, part2!, worldFireSegment2.Point1))
                {
                    bool canFire = (!onlyIfChained && ValidateShip(weapon, candidate))
                        || (weapon.Rules.ChainFireToggleComponent.HasValue && ValidateChaining(weapon, updateCaching, part2!));
                    if (canFire || !candidate.IsJunk || (!weapon.Rules.IgnoreJunkLOSChecks && candidate.Rules.JunkBlocksWeaponLOS && (targetShip == null || !targetShip.Rules.JunkBlocksWeaponLOS)))
                    {
                        result = canFire ? part2 : null;
                        worldPoint = hitPoint;
                        bestDistSq = distSq;
                    }
                }
            }
            return result;
        }

        private static void EnqueueAutoExplicitSelfTarget(FixedWeapon weapon, Part part)
        {
            weapon.Sim!.EnqueueDeterministic(weapon.Ship!.UniqueID, () =>
            {
                var target = new WeaponTarget(weapon, part, weapon.Ship!.Weapons.AllocGlobalTargetID(), true);
                weapon.ExplicitTargets.EnqueueTarget(target, append: false, confirmed: true);
            });
        }

        private static bool IsPartInRange(FixedWeapon weapon, Part target, Vector2 worldSpawnLoc) =>
            weapon.GetTargetingEmitter().TryGetAimLocation(target, considerDelay: true, out Vector2 aimLoc)
            && aimLoc.DistanceSquaredTo(in worldSpawnLoc) <= weapon.GetEffectiveRange(WeaponCoverageMode.Confirmed, allowStretchedRange: true).Squared();

        private static bool ValidateChaining(FixedWeapon weapon, bool updateCaching, Part part)
        {
            if (!part.Ship!.IsAlliesWith(weapon.Ship!))
                return false;
            if (!part.TryGetComponent(weapon.Rules.ChainFireToggleComponent!.Value, out IPartComponentToggle? component))
                return false;
            if (updateCaching)
                weapon._cachedChainFireToggle = component;
            return component.IsToggleOn;
        }

        private static bool ValidatePart(FixedWeapon weapon, ITarget? explicitTarget, Part? part)
        {
            if (part == null || !part.IsAlive)
                return false;
            if (part.Ship == weapon.Ship)
                return true;
            if (part != explicitTarget && HasAlliedSalvageJob(part, weapon.Ship!))
                return false;
            if (!weapon.Rules.AllowFireInFogOfWar)
                return weapon.Sim!.Ships.TeamSightCirclesContains(weapon.Ship!.Metadata.Team, ((ITarget)part).DetWorldCenter, deterministic: true, part.Ship!.IsHiddenToSight);
            return true;
        }

        private static bool ValidateShip(FixedWeapon weapon, Ship ship)
        {
            if (!ship.ExistsInSim(weapon.Sim!))
                return false;
            if (weapon.GetShipTarget(checkRange: false, checkProhibited: true) == ship)
                return ship.CanBeAttackedBy(weapon.Ship!, allowSelfTarget: true);
            return ship.IsEnemiesWith(weapon.Ship!);
        }
    }

    // ---- 2. TurretWeapon.TryAcquireShipPartTarget -----------------------------------------------------------------------

    [ThreadStatic] private static TurretWeapon? _turretWeapon;
    [ThreadStatic] private static Ship? _turretShip;
    [ThreadStatic] private static bool _turretIncludeStructure;
    private static readonly Func<Fixture, Vector2, bool> TurretRaycastCondition = TurretShipCondition;

    private static bool TurretShipCondition(Fixture fixture, Vector2 point) =>
        fixture.Body!.UserData == _turretShip && _turretWeapon!.RaycastForTarget(fixture, point, _turretIncludeStructure);

    internal static Fixture? TurretShipRaycast(TurretWeapon weapon, Ship targetShip, bool includeStructure, Vector2 center, Vector2 end, out Vector2 hitPoint)
    {
        TurretWeapon? prevWeapon = _turretWeapon;
        Ship? prevShip = _turretShip;
        bool prevInclude = _turretIncludeStructure;
        _turretWeapon = weapon;
        _turretShip = targetShip;
        _turretIncludeStructure = includeStructure;
        try
        {
            return weapon.Sim!.PhysicsWorld.RayCastFirst(center, end, out hitPoint, out _, Category.Cat1, 0f, TurretRaycastCondition);
        }
        finally
        {
            _turretWeapon = prevWeapon;
            _turretShip = prevShip;
            _turretIncludeStructure = prevInclude;
        }
    }

    internal static class TurretAcquire
    {
        private const string MethodSha = "EA96B3BB4CCD05CE8C047CD73D997701BCC2AC66442E91E094FE39C3B0AB21F0";
        private const string LambdaSha = "DF2F730083A72076657BB24950827243B0BD354FD1745D96B3914D25A01105ED";

        internal static readonly MethodInfo Target = RequireMethod(typeof(TurretWeapon), "TryAcquireShipPartTarget");

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, MethodSha, "TurretWeapon.TryAcquireShipPartTarget");
            Type dc = typeof(TurretWeapon).GetNestedType("<>c__DisplayClass41_0", BindingFlags.NonPublic | BindingFlags.Public)
                ?? throw new MissingMemberException(nameof(TurretWeapon), "<>c__DisplayClass41_0");
            Pin(RequireMethod(dc, "<TryAcquireShipPartTarget>b__0"), LambdaSha, "TurretWeapon.TryAcquireShipPartTarget.Lambda");

            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldarg_3),
                new CodeInstruction(OpCodes.Ldarg_S, (byte)4),
                new CodeInstruction(OpCodes.Ldarg_S, (byte)5),
                new CodeInstruction(OpCodes.Ldarg_S, (byte)6),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(TurretAcquire), nameof(Run))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }

        internal static bool Run(TurretWeapon weapon, Rand rand, Sector worldSector, Ship? explicitShipTarget, Ship targetShip, bool skipStructureTargets, [MaybeNullWhen(false)] out ITarget target)
        {
            target = null;
            Vector2 center = worldSector.Circle.Center;
            Arc tangents = targetShip.Parts.GetDetWorldConvexHullTangents(center) ?? Arc.ThreeSixty;
            Arc? arc = worldSector.Arc.FindIntersection(in tangents);
            if (arc.HasValue)
            {
                Direction direction = rand.Direction(arc.Value);
                Vector2 end = worldSector.Circle.Center + Vector2.FromAngle(direction) * worldSector.Circle.Radius;
                Fixture? fixture = !weapon.Rules.AllowFireWithBlockedLOS
                    ? weapon.Sim!.PhysicsWorld.RayCastFirst(
                        center, end, out Vector2 hitPoint, out _, Category.Cat1, 0f,
                        skipStructureTargets ? weapon._raycastForTarget : weapon._raycastForTargetIncludingStructure)
                    : TurretShipRaycast(weapon, targetShip, !skipStructureTargets, center, end, out hitPoint);
                if (fixture != null)
                {
                    Ship ship = (Ship)fixture.Body!.UserData!;
                    if (ship.ExistsInSim(weapon.Sim!) && ship.CanBeAttackedBy(weapon.Ship!) && (ship == explicitShipTarget || ship.IsEnemiesWith(weapon.Ship!)))
                    {
                        Part? contactPart = ship.Physics.GetContactPart(fixture, hitPoint, out _);
                        if (weapon.IsTargetValid(contactPart, explicitShipTarget))
                            target = contactPart;
                    }
                }
            }
            return target != null;
        }
    }

    // ---- 3. TurretWeapon.IsTargetValid (SalvageJob predicate elimination) -----------------------------------------------

    internal static class TurretSalvageCheck
    {
        private const string MethodSha = "94A5EEAA12A993A63B76A1A9AF1BF8D5F2EA367BF8801B422994CFCC2648E9E4";
        private const string LambdaSha = "1A98EE4FD1548D3CE766D6A37244C8FF9824E9E6881C4F2E67A79E3B8D31683F";

        internal static readonly MethodInfo Target = RequireMethod(typeof(TurretWeapon), "IsTargetValid");
        private static readonly MethodInfo ShipGetter = AccessTools.PropertyGetter(typeof(PartComponent), nameof(PartComponent.Ship))
            ?? throw new MissingMethodException(nameof(PartComponent), "get_Ship");

        /// <summary>Replaces <c>SalvageJob.HasSalvageJob(part, sj =&gt; sj.Ship.IsAlliesWith(Ship))</c> with <see cref="HasAlliedSalvageJob"/>.</summary>
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = Patcher.RequireIl(instructions, MethodSha, "TurretWeapon.IsTargetValid");
            Pin(RequireMethod(typeof(TurretWeapon), "<IsTargetValid>b__52_0"), LambdaSha, "TurretWeapon.IsTargetValid.Lambda");
            Pin(HasSalvageJobMethod, HasSalvageJobSha, "SalvageJob.HasSalvageJob");

            // Pinned shape: [99] ldloc.0 (part), [100] ldarg.0, [101] ldftn b__52_0, [102] newobj Predicate, [103] ldc.i4.1, [104] call HasSalvageJob.
            int call = code.FindIndex(ci => ci.Calls(HasSalvageJobMethod));
            if (call != 104 || code[100].opcode != OpCodes.Ldarg_0 || code[101].opcode != OpCodes.Ldftn
                || code[102].opcode != OpCodes.Newobj || code[103].opcode != OpCodes.Ldc_I4_1)
                throw new InvalidOperationException("TurretWeapon.IsTargetValid: unexpected HasSalvageJob site");
            for (int i = 101; i <= 104; i++)
            {
                if (code[i].labels.Count != 0 || code[i].blocks.Count != 0)
                    throw new InvalidOperationException("TurretWeapon.IsTargetValid: unexpected label/block in HasSalvageJob sequence");
            }
            code[101] = new CodeInstruction(OpCodes.Call, ShipGetter);
            code[102] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(WeaponSightsAlloc), nameof(HasAlliedSalvageJob)));
            code[103] = new CodeInstruction(OpCodes.Nop);
            code[104] = new CodeInstruction(OpCodes.Nop);
            return code;
        }
    }

    // ---- 4. BeamEmitter.DoSecondaryRaycast ------------------------------------------------------------------------------

    [ThreadStatic] private static BeamEmitter? _beamEmitter;
    [ThreadStatic] private static BeamEmitter.HitObject _secondaryHit;
    private static readonly Func<Fixture, Vector2, bool> SecondaryRaycastCondition = ValidateSecondaryHitUnboxed;

    internal static bool ValidateSecondaryHitUnboxed(Fixture fixture, Vector2 worldPoint)
    {
        BeamEmitter beam = _beamEmitter!;
        EffectFilter filter = beam.Rules.SecondaryFilter;
        if (fixture.UserData is ArcShield arcShield)
        {
            if (!filter.ValidateHitShield(arcShield, beam.Ship, null, beam.GetShipTarget(checkProhibited: true))
                || !arcShield.ValidateShieldHit(worldPoint, (worldPoint - beam._tempWorldSpawnLoc) * 10000f))
            {
                return false;
            }
            _secondaryHit = new BeamEmitter.HitObject(null, null, arcShield, null, null);
            return true;
        }
        object? userData = fixture.Body!.UserData;
        if (userData is SpaceCrew spaceCrew)
        {
            int sourcePlayer = beam.Sim!.CurrentActionSourcePlayer?.PlayerId ?? beam.Ship!.Metadata.PlayerIndex;
            if (!filter.ValidateHitCrew(spaceCrew, beam.Ship, sourcePlayer, beam.GetShipTarget(checkProhibited: true)))
                return false;
            _secondaryHit = new BeamEmitter.HitObject(null, null, null, spaceCrew, null);
            return true;
        }
        if (userData is Ship hitShip)
        {
            if (!beam.IsShipHitValid(hitShip, fixture))
                return false;
            int sourcePlayer = beam.Sim!.CurrentActionSourcePlayer?.PlayerId ?? beam.Ship!.Metadata.PlayerIndex;
            if (!filter.ValidateHitShip(hitShip, beam.Ship, sourcePlayer, beam.GetShipTarget(checkProhibited: true)))
                return false;
            Part? hitPart = hitShip.Physics.GetContactPart(fixture, worldPoint, out BaseCollider? hitCollider);
            if (!filter.ValidateHitPart(hitPart))
                return false;
            _secondaryHit = new BeamEmitter.HitObject(hitPart, hitCollider, null, null, null);
            return true;
        }
        throw new NotSupportedException();
    }

    internal static class BeamSecondary
    {
        private const string DoSecondarySha = "01354673FAE895D290294FB3E788DCBE4427D4479293F6E9593A7895276BBCB0";
        private const string ValidateSha = "9F029B21EAD623F1889F6108CA3699D7F69A8D68D5A7DDE122BA795960CEAA1F";
        private const string SourcePlayerSha = "E3D27BFF39B05DF1D895AAAB716E3417F2452E904497E1C7FCEEE0BE06165A98";
        private const string FilterShipSha = "E2D117F2CFDDBF1176D98E32C1FD0C60EDAB60DD69809D88409CC6D5278551D7";
        private const string FilterPartSha = "9F59008B1F7A786ADAEEEA4135108BAF52693A7673EE4B2D19ED5A5FE68D7261";

        internal static readonly MethodInfo Target = RequireMethod(typeof(BeamEmitter), "DoSecondaryRaycast");

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            _ = Patcher.RequireIl(instructions, DoSecondarySha, "BeamEmitter.DoSecondaryRaycast");
            Pin(RequireMethod(typeof(BeamEmitter), "ValidateSecondaryHit"), ValidateSha, "BeamEmitter.ValidateSecondaryHit");
            Pin(RequireMethod(typeof(BeamEmitter), "<ValidateSecondaryHit>g___GetSourcePlayerIndex|90_0"), SourcePlayerSha, "BeamEmitter._GetSourcePlayerIndex");
            Pin(RequireMethod(typeof(BeamEmitter), "<ValidateSecondaryHit>g___FilterHitShip|90_1"), FilterShipSha, "BeamEmitter._FilterHitShip");
            Pin(RequireMethod(typeof(BeamEmitter), "<ValidateSecondaryHit>g___FilterHitPart|90_2"), FilterPartSha, "BeamEmitter._FilterHitPart");

            return
            [
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Ldarg_3),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(BeamSecondary), nameof(Run))),
                new CodeInstruction(OpCodes.Ret),
            ];
        }

        internal static BeamEmitter.RaycastHitInfo Run(BeamEmitter beam, Vector2 worldOrigin, Vector2 endPoint, float radius)
        {
            EffectFilter filter = beam.Rules.SecondaryFilter;
            Category category = Category.None;
            if (filter.OperationalHealth) category |= Category.Cat2;
            if (filter.StructuralHealth) category |= Category.Cat3;
            if (filter.Shields) category |= Category.Cat9;
            if (filter.Crew) category |= Category.Cat10;

            BeamEmitter? prevBeam = _beamEmitter;
            BeamEmitter.HitObject prevHit = _secondaryHit;
            _beamEmitter = beam;
            _secondaryHit = default;
            try
            {
                Fixture? fixture = beam.Sim!.PhysicsWorld.RayCastFirst(
                    worldOrigin, endPoint, out Vector2 hitPoint, out Vector2 hitNormal, category, radius, SecondaryRaycastCondition);
                BeamEmitter.HitObject hitObject = fixture != null ? _secondaryHit : default;
                return new BeamEmitter.RaycastHitInfo(new BeamEmitter.RaycastResult(fixture, hitPoint, hitNormal), hitObject);
            }
            finally
            {
                _beamEmitter = prevBeam;
                _secondaryHit = prevHit;
            }
        }
    }
}
