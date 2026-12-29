using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Cosmoteer.Data;
using Cosmoteer.Game;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Modes.Creative;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Defenses;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Simulation;
using Halfling.Geometry;
using Halfling.Physics2D.Collision;
using Halfling.Physics2D.Dynamics;
using Halfling.Random;
using Halfling.Scene2D.Physics;
using Halfling.Timing;
using HarmonyLib;
using Xunit;
using HitInfo = Cosmoteer.Ships.Parts.Weapons.BeamEmitter.HitInfo;
using V = Halfling.Geometry.Vector2;

namespace UnofficialPatch.Tests;

[Collection("Harmony")]
public sealed class BeamParallelTests
{
    [Fact]
    public void NativeDependenciesArePinned() => BeamParallel.ValidateNative();

    private static readonly MethodInfo ParallelFor = AccessTools.Method(typeof(Halfling.Performance.FastParallel), nameof(Halfling.Performance.FastParallel.For));
    private static readonly MethodInfo ParallelWait = AccessTools.GetDeclaredMethods(typeof(Halfling.Performance.FastParallel))
        .Single(m => m.Name.Contains("g___WaitUntilFinished|", StringComparison.Ordinal));
    private static KnownLoaderPatches.Registration Reg(MethodBase target, string owner, KnownLoaderPatches.Kind kind, Type hookType, string hook) =>
        new(target, owner, kind, AccessTools.Method(hookType, hook));

    [Fact]
    public void OnlyTheBenchPhaseTimingRegistrationsAreExempt()
    {
        const string bench = BeamParallel.BenchPhaseTimingOwner;
        Type timing = typeof(Bench.FramePhaseTiming);
        Assert.True(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, bench, KnownLoaderPatches.Kind.Prefix, timing, "ForPrefix")));
        Assert.True(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, bench, KnownLoaderPatches.Kind.Finalizer, timing, "ForFinalizer")));
        Assert.True(BeamParallel.BenchPhaseTiming(Reg(ParallelWait, bench, KnownLoaderPatches.Kind.Prefix, timing, "WaitPrefix")));
        Assert.True(BeamParallel.BenchPhaseTiming(Reg(ParallelWait, bench, KnownLoaderPatches.Kind.Finalizer, timing, "WaitFinalizer")));
        // Other owner, other hook method or type, other kind, other target: not exempt.
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, "someone.else", KnownLoaderPatches.Kind.Prefix, timing, "ForPrefix")));
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, bench, KnownLoaderPatches.Kind.Prefix, timing, "WaitPrefix")));
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, bench, KnownLoaderPatches.Kind.Prefix, typeof(ForeignTiming), nameof(ForeignTiming.ForPrefix))));
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, bench, KnownLoaderPatches.Kind.Postfix, timing, "ForPrefix")));
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(ParallelFor, bench, KnownLoaderPatches.Kind.Transpiler, timing, "ForPrefix")));
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(BeamParallel.BucketTarget, bench, KnownLoaderPatches.Kind.Prefix, timing, "ForPrefix")));
        Assert.False(BeamParallel.BenchPhaseTiming(Reg(AccessTools.Method(typeof(World), "RayCast"), bench, KnownLoaderPatches.Kind.Prefix, timing, "ForPrefix")));
    }

    /// <summary>Live Harmony registrations on FastParallel.For through the foreign-patch scan: the bench pair keeps beam optimizations on,
    /// any other hook there turns them off. (Only FastParallel registrations are scanned: other test classes patch the game.)</summary>
    [Fact]
    public void ForeignDispatcherPatchTurnsFrozenOff()
    {
        static string? Scan() => BeamParallel.FirstForeign(
            HarmonyPatchIdentity.ReadRuntimeView().Registrations.Where(r => r.Target.DeclaringType == typeof(Halfling.Performance.FastParallel)), _ => false);
        var bench = new Harmony(BeamParallel.BenchPhaseTimingOwner);
        var foreign = new Harmony("UnofficialPatch.Tests.ForeignDispatcher");
        try
        {
            bench.Patch(ParallelFor, prefix: new HarmonyMethod(typeof(Bench.FramePhaseTiming), "ForPrefix"),
                finalizer: new HarmonyMethod(typeof(Bench.FramePhaseTiming), "ForFinalizer"));
            bench.Patch(ParallelWait, prefix: new HarmonyMethod(typeof(Bench.FramePhaseTiming), "WaitPrefix"),
                finalizer: new HarmonyMethod(typeof(Bench.FramePhaseTiming), "WaitFinalizer"));
            Assert.Equal(4, HarmonyPatchIdentity.ReadRuntimeView().Registrations.Count(r => r.Owner == bench.Id));
            Assert.Null(Scan());
            foreign.Patch(ParallelFor, postfix: new HarmonyMethod(typeof(ForeignTiming), nameof(ForeignTiming.ForPrefix)));
            Assert.Contains("UnofficialPatch.Tests.ForeignDispatcher", Scan());
            foreign.UnpatchAll(foreign.Id);
            Assert.Null(Scan());
            bench.Patch(ParallelFor, postfix: new HarmonyMethod(typeof(Bench.FramePhaseTiming), "ForPrefix")); // bench owner, wrong kind
            Assert.NotNull(Scan());
        }
        finally { foreign.UnpatchAll(foreign.Id); bench.UnpatchAll(bench.Id); }
        Assert.Null(Scan());
    }

    private static class ForeignTiming
    {
        public static void ForPrefix() { }
    }

    [Fact]
    public void OnlyAuditedExactModePairsAreOwned()
    {
        SimRoot sim = Shell<SimRoot>(); GameRoot game = Shell<GameRoot>(); sim.Game = game;
        bool With(object simMode, object gameMode)
        {
            Set(sim, "<Mode>k__BackingField", simMode); Set(game, "<Mode>k__BackingField", gameMode);
            return BeamParallel.AuditedMode(sim);
        }
        Assert.True(With(Shell<CreativeSimModeManager>(), Shell<CreativeGameModeManager>()));
        Assert.True(With(Shell<Cosmoteer.Modes.Career.CareerSimModeManager>(), Shell<Cosmoteer.Modes.Career.CareerGameModeManager>()));
        Assert.False(With(Shell<Cosmoteer.Modes.Career.CareerSimModeManager>(), Shell<CreativeGameModeManager>())); // mismatched pair
        Assert.False(With(Shell<Cosmoteer.Modes.SimModeManager>(), Shell<Cosmoteer.Modes.GameModeManager>())); // base, unaudited
    }

    [Fact]
    public void CompatibilityCacheSeesEveryHarmonyChange()
    {
        var harmony = new Harmony("UnofficialPatch.Tests.BeamParallel.State");
        try
        {
            var snapshot = new BeamParallel.HarmonySnapshot();
            snapshot.Remember();
            Assert.True(snapshot.Unchanged());
            MethodInfo target = AccessTools.Method(typeof(BeamParallelTests), nameof(PatchTarget));
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(BeamParallelTests), nameof(PatchPrefix)));
            Assert.False(snapshot.Unchanged());
            snapshot.Remember();
            Assert.True(snapshot.Unchanged());
            harmony.Unpatch(target, HarmonyPatchType.Prefix, harmony.Id); // same key, replaced patch-info array
            Assert.False(snapshot.Unchanged());
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)] private static int PatchTarget() => 1;
    private static void PatchPrefix() { }

    /// <summary>An unaudited target getter is refused by the graph check and never invoked.</summary>
    [Fact]
    public void UnknownTargetGetterIsNeverInvoked()
    {
        RecordingWeapon.Calls = 0;
        using var f = new Setup("operational");
        f.Beams[0]._getTargetFrom = Shell<RecordingWeapon>();
        Assert.False(BeamParallel.QueryGraphVetted(f.Beams[0], f.Sim, out string? why));
        Assert.Equal("target graph: provider type", why);
        Assert.Equal(0, RecordingWeapon.Calls);
    }

    [Theory]
    [InlineData("own", true)]
    [InlineData("own-shield", true)]
    [InlineData("own-accept-parts", true)] // own operational cells accepted: only the structural ray (Cat3, rejected by PenetratesStructure) skips
    [InlineData("own-secondary-self", true)] // own ship passes the secondary filter: only the structural ray skips
    [InlineData("own-accept-shield", true)] // own shield accepted by ShieldCollisions: only the secondary ray skips
    [InlineData("secondary", false)]
    public void OwnBodySkipMatchesNative(string scenario, bool skips)
    {
        var harmony = new Harmony("UnofficialPatch.Tests.BeamOwnBodySkip");
        try
        {
            using var f = new Setup(scenario, beams: 4);
            var rands = new List<(ulong, ulong)>();
            var natives = Enumerable.Range(0, 4).Select(i => { HitInfo n = f.Native(i); rands.Add(f.RandAfterNative); return n; }).ToList();
            foreach ((MethodBase target, Type patch) in BeamOwnBodySkip.Targets)
            {
                HarmonyMethod? Hook(string name) => patch.GetMethod(name, BindingFlags.Public | BindingFlags.Static) is { } m ? new HarmonyMethod(m) : null;
                harmony.Patch(target, Hook("Prefix"), Hook("Postfix"), finalizer: Hook("Finalizer"));
            }
            BeamOwnBodySkip.SetReadyForTests(true);
            long skipsBefore = BeamOwnBodySkip.Skips;
            for (int i = 0; i < 4; i++)
            {
                HitInfo patched = f.Native(i);
                try
                {
                    Assert.Null(BeamParallel.Difference(natives[i], patched));
                    Assert.Equal(rands[i], f.RandAfterNative);
                }
                finally { patched.Dispose(); }
            }
            Assert.Equal(skips, BeamOwnBodySkip.Skips > skipsBefore);
            if (scenario.StartsWith("own", StringComparison.Ordinal) && scenario is not ("own-accept-parts" or "own-secondary-self"))
                Assert.True(natives.Any(n => n.Operational.Hit.Part != null || n.Structural.Part != null || n.Operational.Hit.Shield != null), "beams must reach a hit");
            if (scenario is "own-accept-parts" or "own-secondary-self") Assert.Contains(natives, n => n.Length < 50f); // clipped by an own cell: the walk that must not be skipped
            natives.ForEach(n => n.Dispose());
        }
        finally
        {
            BeamOwnBodySkip.SetReadyForTests(false);
            harmony.UnpatchAll(harmony.Id);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("ReSharper", "ClassCannotBeInstantiated", Justification = "Only uninitialized shells are created.")]
    private sealed class RecordingWeapon : FixedWeapon
    {
        internal static int Calls;
        private RecordingWeapon() : base(null!) { }
        public override Ship? GetShipTarget(bool checkRange, bool checkProhibited) { Calls++; return null; }
        public override ITarget? GetFireTarget(bool checkRange, bool checkArc, bool checkProhibited, bool includeExplicitTarget) { Calls++; return null; }
    }

    // --- Harness -------------------------------------------------------------------------------------------------------

    private sealed class Setup : IDisposable
    {
        internal readonly SimRoot Sim = Shell<SimRoot>();
        internal readonly GameRoot Game = Shell<GameRoot>();
        internal readonly World World = new(new DynamicTreeBroadPhase<BodyFixtureProxy>());
        internal readonly Ship Source;
        internal readonly WeaponManager Manager = Shell<WeaponManager>();
        internal readonly List<BeamEmitter> Beams = [];
        private readonly string _scenario;
        internal (ulong, ulong) RandAfterNative;

        internal Setup(string scenario, int beams = 1)
        {
            _scenario = scenario;
            Sim.SceneThread = Thread.CurrentThread; Sim.Game = Game; Game.NetManager = Shell<SPManager>();
            Set(Sim, "_sourcePlayerStack", new Stack<ActionSourcePlayer?>());
            var mode = Shell<CreativeSimModeManager>(); Set(Sim, "<Mode>k__BackingField", mode); Set(mode, "<Sim>k__BackingField", Sim);
            Set(Game, "<Mode>k__BackingField", Shell<CreativeGameModeManager>());
            var p0 = Shell<PlayerState>(); Set(p0, "<Team>k__BackingField", 0);
            var p1 = Shell<PlayerState>(); Set(p1, "<Team>k__BackingField", 1);
            Set(Game, "_playerStates", new SortedDictionary<int, PlayerState> { [0] = p0, [1] = p1 });
            Set(Sim, "<PhysicsWorld>k__BackingField", World);
            Source = NewShip(0, new V(0f, 0f), 11);
            Set(Source, "<Weapons>k__BackingField", Manager); Set(Manager, "<Ship>k__BackingField", Source);
            for (int i = 0; i < beams; i++) Beams.Add(NewBeam(i, Source));
            Set(Manager, "_emittingBeams", new List<BeamEmitter>(Beams));
            BuildTargets();
            if (IsOwn) BuildOwn();
            World.ProcessChanges();
        }

        private Ship NewShip(int player, V location, ulong seed, Body? body = null)
        {
            var ship = Shell<Ship>();
            Set(ship, "_root", Sim); Set(ship, "p_scale", V.One);
            var metadata = Shell<ShipMetadata>(); Set(metadata, "<PlayerIndex>k__BackingField", player); Set(metadata, "<Ship>k__BackingField", ship);
            Set(ship, "<Metadata>k__BackingField", metadata);
            var parts = Shell<PartsManager>(); Set(parts, "<Ship>k__BackingField", ship);
            Set(parts, "_partsByCell", new Dictionary<IntVector2, Part>()); Set(parts, "_orderedParts", new List<Part>());
            Set(ship, "<Parts>k__BackingField", parts);
            body ??= World.CreateBody();
            body.SetTransform(location, 0f);
            body.UserData = ship;
            var physics = Shell<ShipPhysics>(); Set(physics, "<Ship>k__BackingField", ship);
            var wrapper = Shell<ScenePhysicsWrapper>(); Set(wrapper, "<Body>k__BackingField", body);
            Set(physics, "<PhysicsWrapper>k__BackingField", wrapper);
            Set(ship, "<Physics>k__BackingField", physics);
            Set(ship, "<Rand>k__BackingField", new FastRand(seed));
            return ship;
        }

        private static EffectFilter Filter(EffectFilter.Defaults defaults) => new(defaults);

        private BeamEmitter NewBeam(int index, Ship owner)
        {
            var rules = Shell<BeamEmitterRules>();
            var range = Shell<ModifiableFloat>(); range.BaseValue = 400f; Set(rules, "Range", range);
            Set(rules, "Width", 0.5f);
            Set(rules, "SecondaryFilter", Filter(EffectFilter.Defaults.Enemy));
            Set(rules, "ShieldCollisions", Filter(EffectFilter.Defaults.Enemy));
            Set(rules, "CrewCollisions", Filter(EffectFilter.Defaults.CollisionsOff));
            Set(rules, "AttenuatorCollisions", Filter(EffectFilter.Defaults.Enemy));
            foreach (string flag in new[] { "FriendlyShipLowCollisions", "FriendlyShipHighCollisions", "NonFriendlyShipLowCollisions", "NonFriendlyShipHighCollisions" })
                Set(rules, flag, !(IsOwn && _scenario is not ("own-accept-parts" or "own-secondary-self") && flag.StartsWith("Friendly", StringComparison.Ordinal)));
            if (_scenario == "own-secondary-self") { var secondary = Filter(EffectFilter.Defaults.Enemy); secondary.Self = true; secondary.Friendlies = true; Set(rules, "SecondaryFilter", secondary); }
            if (_scenario == "own-accept-shield") { var shields = Filter(EffectFilter.Defaults.Enemy); shields.Self = true; shields.Friendlies = true; Set(rules, "ShieldCollisions", shields); }
            Set(rules, "PenetratesStructure", true);
            var spreadMin = Shell<ModifiableAngle>(); var spreadMax = Shell<ModifiableAngle>();
            spreadMin.BaseValue = -0.05f; spreadMax.BaseValue = 0.05f;
            Set(rules, "Spread", new Halfling.Range<ModifiableAngle>(spreadMin, spreadMax));
            if (_scenario == "secondary" || IsOwn)
            {
                var width = Shell<ModifiableFloat>(); width.BaseValue = 6f; Set(rules, "SecondaryWidth", width);
            }
            var partRules = Shell<PartRules>(); partRules.Size = new IntVector2(1, 1); Set(partRules, "TypeCategories", new HashSet<ID<PartCategory>>());
            var part = Shell<Part>(); Set(part, "<Rules>k__BackingField", partRules); Set(part, "p_ship", owner); Set(part, "_components", new List<PartComponent>());
            Set(part, "<Location>k__BackingField", new IntVector2(0, index * 2));
            var beam = Shell<BeamEmitter>();
            Set(beam, "<Rules>k__BackingField", rules); Set(beam, "<Part>k__BackingField", part);
            Set(beam, "_validateHit", AccessTools.Method(typeof(BeamEmitter), "ValidateHit").CreateDelegate<Func<Fixture, V, bool>>(beam));
            Set(beam, "<IsToggleOn>k__BackingField", true);
            beam._emissionTimeRemaining = (Time)1f;
            beam._effectsScale = 1f;
            beam._length = 50f;
            return beam;
        }

        private static void AddPart(Ship ship, IntVector2 cell, HealthType health)
        {
            var rules = Shell<PartRules>(); rules.Size = new IntVector2(1, 1); Set(rules, "HealthType", health); Set(rules, "TypeCategories", new HashSet<ID<PartCategory>>());
            var part = Shell<Part>(); Set(part, "<Rules>k__BackingField", rules); Set(part, "p_ship", ship); Set(part, "<Location>k__BackingField", cell);
            Set(part, "_components", new List<PartComponent>());
            ship.Parts._partsByCell[cell] = part;
        }

        private void BuildTargets()
        {
            // An enemy ship 100 units ahead: a row of structural cells, then operational cells behind them.
            Body body = World.CreateBody();
            body.UseWholeBodyBroadPhase = true;
            Ship target = NewShip(1, new V(100f, -10f), 22, body);
            for (int y = 0; y < 24; y++)
            {
                for (int x = 0; x < 6; x++)
                {
                    HealthType health = x < 3 ? HealthType.Structural : HealthType.Operational;
                    AddPart(target, new IntVector2(x, y), health);
                }
            }
            void Rect(int left, int width, Category category)
            {
                Fixture fixture = body.CreateRectangle(width, 24f, 1f, new System.Numerics.Vector2(left + width / 2f, 12f));
                fixture.CollisionCategories = category;
                fixture.UserData = new ShipPhysics.CellsFixtureInfo(new IntRect(left, 0, width, 24), 1f, fixture);
            }
            Rect(0, 3, Category.Cat3 | Category.Cat4);
            Rect(3, 3, Category.Cat2 | Category.Cat4);
        }

        private bool IsOwn => _scenario.StartsWith("own", StringComparison.Ordinal);

        /// <summary>
        /// Own-ship fixtures around the emitters (whole-body broad phase): structural low cells behind and beside the beam
        /// start, operational high cells in front of it, and (own-shield scenarios) an own arc shield over the start.
        /// </summary>
        internal void BuildOwn()
        {
            Body body = Source.Physics.Body!;
            body.UseWholeBodyBroadPhase = true;
            void Rect(int left, int top, int width, int height, Category category)
            {
                Fixture fixture = body.CreateRectangle(width, height, 1f, new System.Numerics.Vector2(left + width / 2f, top + height / 2f));
                fixture.CollisionCategories = category;
                fixture.UserData = new ShipPhysics.CellsFixtureInfo(new IntRect(left, top, width, height), 1f, fixture);
            }
            Rect(-12, -6, 12, 30, Category.Cat1 | Category.Cat3 | Category.Cat4);
            Rect(2, -6, 2, 30, Category.Cat1 | Category.Cat2 | Category.Cat5);
            Rect(5, -6, 1, 30, Category.Cat1 | Category.Cat3 | Category.Cat5);
            Rect(-14, -6, 2, 30, Category.Cat1); // outside every beam filter: IsShipHitValid would accept it, but no walk visits it
            if (_scenario is "own-shield" or "own-accept-shield") AddShield(Source, body, warm: true, at: new IntVector2(-2, 1));
            if (_scenario == "own-secondary-self") // real own parts under the cells, so the secondary part filter can accept them
                for (int y = -6; y < 24; y++) { AddPart(Source, new IntVector2(2, y), HealthType.Operational); AddPart(Source, new IntVector2(3, y), HealthType.Operational); }
        }

        /// <summary>A full-circle arc shield in front of the target, centred on its part component location.</summary>
        private static void AddShield(Ship target, Body body, bool warm, IntVector2? at = null)
        {
            var rules = Shell<PartRules>(); rules.Size = new IntVector2(1, 1); Set(rules, "HealthType", HealthType.Operational); Set(rules, "TypeCategories", new HashSet<ID<PartCategory>>());
            var part = Shell<Part>(); Set(part, "<Rules>k__BackingField", rules); Set(part, "p_ship", target); Set(part, "<Location>k__BackingField", at ?? new IntVector2(-8, 12));
            Set(part, "_components", new List<PartComponent>());
            var shield = Shell<ArcShield>(); Set(shield, "<Part>k__BackingField", part); Set(shield, "<IsOperational>k__BackingField", true);
            Set(shield, "<RulesLocation>k__BackingField", new V(0.5f, 0.5f)); Set(shield, "<RulesRotation>k__BackingField", (Direction)MathF.PI);
            if (warm)
            {
                Set(shield, "_hasRulesLoc", true); Set(shield, "_hasRulesRot", true);
                Set(shield, "_cachedArcAngle", (Angle?)(Angle)6.2f); Set(shield, "_cachedArcRadius", (float?)6f);
            }
            V center = part.TransformPointFromRules(new V(0.5f, 0.5f));
            Fixture fixture = body.CreateCircle(6f, 1f, center);
            fixture.CollisionCategories = Category.Cat9;
            fixture.UserData = shield;
        }

        internal (ulong, ulong) RandState() { Source.Rand.GetState(out ulong a, out ulong b); return (a, b); }

        private static (V, Direction, bool) Spread(BeamEmitter b)
        {
            V point = b.GetWorldSpawnLoc();
            Angle min = b.Rules.Spread.Min.GetValue(b.Part, b._effectsScale), max = b.Rules.Spread.Max.GetValue(b.Part, b._effectsScale);
            Direction direction = b.GetWorldSpawnDir() + b.Rand.Angle(min, max);
            return (point, direction, b.InitialHitLength <= 0f);
        }

        /// <summary>The unpatched native GetHitInfo for a beam from the current RNG state (restored afterwards).</summary>
        internal HitInfo Native(int beam = 0)
        {
            (ulong a, ulong b) = RandState();
            (V point, Direction direction, bool isInit) = Spread(Beams[beam]);
            HitInfo info = Beams[beam].GetHitInfo(point, direction, isInit);
            RandAfterNative = RandState();
            Source.Rand.SetState(a, b);
            return info;
        }

        public void Dispose()
        {
            World.Clear();
        }
    }

    private static void Set(object instance, string name, object? value)
    {
        for (Type? type = instance.GetType(); type != null; type = type.BaseType)
        {
            FieldInfo? field = type.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (field == null) continue;
            field.SetValue(instance, value);
            return;
        }
        throw new MissingFieldException(instance.GetType().FullName, name);
    }
    private static T Shell<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}
