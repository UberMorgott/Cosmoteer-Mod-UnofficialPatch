using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Cosmoteer;
using Cosmoteer.Crew;
using Cosmoteer.Data;
using Cosmoteer.Factions;
using Cosmoteer.Game;
using Cosmoteer.Game.Multiplayer;
using Cosmoteer.Modes;
using Cosmoteer.Modes.Career;
using Cosmoteer.Modes.Creative;
using Cosmoteer.Modes.Pvp;
using Cosmoteer.Modes.Pvp.BuildBattle;
using Cosmoteer.Modes.Pvp.Domination;
using Cosmoteer.Modes.Pvp.Elimination;
using Cosmoteer.Modes.Pvp.Pointmatch.Arena;
using Cosmoteer.Ships;
using Cosmoteer.Ships.Blueprints;
using Cosmoteer.Ships.Commands;
using Cosmoteer.Ships.Parts;
using Cosmoteer.Ships.Parts.Logic;
using Cosmoteer.Ships.Parts.Weapons;
using Cosmoteer.Simulation;
using Halfling.Geometry;
using Halfling.Performance;
using Halfling.Physics2D.Collision;
using Halfling.Physics2D.Dynamics;
using Halfling.Scene2D;
using HarmonyLib;
using V = Halfling.Geometry.Vector2;
using HitInfo = Cosmoteer.Ships.Parts.Weapons.BeamEmitter.HitInfo;
using HitObject = Cosmoteer.Ships.Parts.Weapons.BeamEmitter.HitObject;
using StructuralHitInfo = Cosmoteer.Ships.Parts.Weapons.BeamEmitter.StructuralHitInfo;

namespace UnofficialPatch;

/// <summary>
/// Native pins, eligibility/purity audits, and foreign-patch checks shared by <see cref="BeamOwnBodySkip"/> and
/// <see cref="ParallelIdleParking"/>.
/// </summary>
internal static class BeamParallel
{
    private static readonly Guid GameMvid = new("fd7c0bba-64d3-40b4-a571-bf8b34eb4277");
    private static readonly Guid HalflingMvid = new("29d04acb-ae49-4f3b-8499-f03c9144a3a9");
    private const string GameFileSha = "F9451FBED4A11396C816D3F44EBDD836E48BCE68BA6AEAE28C3E534E037207D4";
    private const string HalflingFileSha = "80213C7C8182CE63B9075A48DFD80A7614B1FA2AB3BCD16A69D5363CF9A4B391";
    internal const string NativeIlSha256 = "A0E218BC5CA1B96C23CEE2CE1528A830E216F1075B719FA003AE8BF6E3212484";

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    internal static readonly MethodInfo BucketTarget = AccessTools.Method(typeof(SceneRoot), "FixedUpdateForBucket", [typeof(int)]);
    internal static readonly MethodInfo EmitTarget = typeof(BeamEmitter).GetMethods(All).Single(m => m.Name.EndsWith(".DoEmitBeam", StringComparison.Ordinal));
    internal static readonly MethodInfo EmitBeamsMethod = AccessTools.Method(typeof(WeaponManager), "EmitBeams");
    private static readonly MethodInfo NativeValidateHit = AccessTools.Method(typeof(BeamEmitter), "ValidateHit");

    /// <summary>Every native method the handwritten query, the replay recomputation and the hooks mirror.</summary>
    internal static IEnumerable<MethodBase> NativeDependencies()
    {
        MethodInfo M(Type type, string name) => type.GetMethod(name, All) ?? throw new MissingMethodException(type.FullName, name);
        IEnumerable<MethodInfo> Locals(Type type, string owner) => type.GetMethods(All).Where(m => m.Name.StartsWith("<" + owner + ">g__", StringComparison.Ordinal)).OrderBy(m => m.Name, StringComparer.Ordinal);
        Type beam = typeof(BeamEmitter);
        foreach (string name in new[] { "GetHitInfo", "ValidateHit", "IsShipHitValid", "ValidateSecondaryHit", "DoOperationalRaycast", "DoStructuralRaycast", "DoSecondaryRaycast", "StopEmission", "GetCurrentRange", "GetStretchRange", "get_InitialHitLength", "GetRangeT", "GetRampUpT", "Cosmoteer.Ships.Parts.Logic.IComponentValueProvider.get_Value" })
            yield return M(beam, name);
        yield return EmitTarget;
        foreach (string owner in new[] { "GetHitInfo", "IsShipHitValid", "ValidateSecondaryHit" })
            foreach (MethodInfo local in Locals(beam, owner)) yield return local;
        yield return M(typeof(WeaponManager), "EmitBeams");
        yield return M(typeof(Emitter), "GetWorldSpawnLoc");
        yield return M(typeof(Emitter), "GetWorldSpawnDir");
        foreach (MethodInfo m in typeof(PhysicsExtensions).GetMethods(All).Where(m => m.Name == "RayCastFirst" && m.GetParameters()[0].ParameterType == typeof(World)).OrderBy(m => m.MetadataToken))
            yield return m;
        yield return M(typeof(World), "RayCast");
        yield return M(typeof(World), "RayCastCallbackBroadPhaseWrapper");
        yield return M(typeof(World), "RayCastCallbackFixturePhaseWrapper");
        yield return M(typeof(Fixture), "RayCast");
        yield return BucketTarget;
        yield return M(typeof(PartMultiValue), "OnValueChanged");
        yield return M(typeof(PartMultiValue), "OnValuesUpdated");
        yield return M(typeof(PartMultiValue), "set_Value");
        yield return M(typeof(BasePartMultiValue), "CalculateValue");
        yield return M(typeof(BasePartMultiValue), "CombineValues");
        yield return M(typeof(BasePartMultiValue), "RoundValue");
        yield return M(typeof(BeamEmitterProxy), "OnEmitterValueChanged");
        yield return M(typeof(BeamEmitterProxy), "get_Value");
        Type occlusion = typeof(PartTileLineScoreValue.LineOcclusionHandler);
        foreach (string name in new[] { "OnFixedUpdate", "HandleOcclusionForLine", "TryGetOccludingObject", "TryGetOccludingFixture", "DoHitEffects", "CreateOrUpdateMediaEffectNode", "EndMediaEffects", "CreateMediaEffectNode" })
            yield return M(occlusion, name);
        foreach (MethodInfo local in Locals(occlusion, "HandleOcclusionForLine").Concat(Locals(occlusion, "TryGetOccludingFixture"))) yield return local;
        yield return M(typeof(PartsManager.FixedUpdateCallbacks), "FixedUpdate");
        // Crew hits (worker copy of the SpaceCrew branches; CrewStop mirrors the reads of ValidateHitCrew).
        Type filter = typeof(EffectFilter);
        yield return M(filter, "ValidateHitCrew");
        yield return M(filter, "get_AffectsCrew");
        foreach (MethodInfo m in filter.GetMethods(All).Where(m => m.Name == "ValidateAllegiance").OrderBy(m => m.MetadataToken)) yield return m;
        yield return M(typeof(SimModeManager), "AreEnemies");
        yield return M(typeof(SimModeManager), "CanDamage");
        yield return M(typeof(CreativeSimModeManager), "CanDamage");
        // Mode overrides reachable from the worker path (AuditedModes): allegiance, damage and invulnerability reads.
        foreach (string name in new[] { "AreAllies", "CanAttack", "IsInvulnerable", "IsHumanPlayerShip", "IsHumanPlayerAllegiance", "GetTeamFromPlayerIndex" })
            yield return M(typeof(SimModeManager), name);
        yield return M(typeof(GameRoot), "GetTeamFromPlayerIndex");
        yield return typeof(GameRoot).GetMethod("GetPlayerState", All, [typeof(int), typeof(bool)]) ?? throw new MissingMethodException(nameof(GameRoot), "GetPlayerState");
        foreach (string name in new[] { "CanBeDamagedBy", "IsEnemiesWith" })
            foreach (MethodInfo m in typeof(Ship).GetMethods(All).Where(m => m.Name == name).OrderBy(m => m.MetadataToken)) yield return m;
        Type career = typeof(CareerSimModeManager);
        foreach (string name in new[] { "AreEnemies", "CanAttack", "IsInvulnerable", "IsHumanPlayerAllegiance", "AreTruced", "HasProtectionAgreement", "get_CombatDifficulty" })
            yield return M(career, name);
        foreach (MethodInfo local in Locals(career, "HasProtectionAgreement")) yield return local;
        yield return M(typeof(CareerGameModeManager), "IsHumanPlayerIndex");
        yield return M(typeof(WantedManager), "IsPlayerWantedBy");
        yield return typeof(FactionRules).GetMethod("GetFaction", All, [typeof(int)]) ?? throw new MissingMethodException(nameof(FactionRules), "GetFaction");
        yield return M(typeof(PlayerIndexes), "IsFactionMilitary");
        yield return M(typeof(PlayerIndexes), "IsFactionCivilian");
        yield return M(typeof(PvpSimModeManager), "CanAttack");
        yield return M(typeof(PvpSimModeManager), "CanDamage");
        yield return M(typeof(BuildBattleSimModeManager), "IsInvulnerable");
        yield return M(typeof(Ship), "get_IsInvulnerable");
        yield return M(typeof(Ship), "get_IsHumanPlayerShip");
        yield return M(typeof(Ship), "ExistsInSim");
        yield return M(typeof(CrewSoul), "get_HomeShip");
        yield return M(typeof(CrewSoul), "get_PlayerIndex");
        yield return M(typeof(SpaceCrew), "get_Soul");
        yield return M(typeof(SimNode), "get_Sim");
        yield return M(typeof(SimObject), "get_UniqueID");
    }

    internal static void ValidateNative()
    {
        PinFile(typeof(BeamEmitter).Assembly, GameFileSha);
        PinFile(typeof(World).Assembly, HalflingFileSha);
        foreach (MethodBase method in NativeDependencies())
        {
            Guid expected = method.Module == typeof(World).Module ? HalflingMvid : GameMvid;
            if (method.Module.ModuleVersionId != expected) throw new NotSupportedException("Beam parallel native MVID changed: " + method);
        }
        _ = Patcher.RequireIl(NativeDependencies().SelectMany(m => PatchProcessor.GetOriginalInstructions(m)), NativeIlSha256, "Beam parallel native dependencies");
    }
    private static void PinFile(Assembly assembly, string expected)
    {
        using FileStream input = File.OpenRead(assembly.Location);
        if (Convert.ToHexString(SHA256.HashData(input)) != expected) throw new NotSupportedException("Beam parallel native file changed: " + assembly.GetName().Name);
    }
    private static readonly Dictionary<MethodBase, byte[]>? HarmonyState =
        AccessTools.Field(typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState"), "state")?.GetValue(null) as Dictionary<MethodBase, byte[]>;
    /// <summary>
    /// Harmony's shared state (method -&gt; serialized patch info) as last seen by one consumer. Every patch, unpatch or
    /// retarget stores a new serialized array (HarmonySharedState.UpdatePatchInfo), so any change fails the reference
    /// comparison. Compared under Harmony's own lock; allocation-free. An unreadable state never matches.
    /// </summary>
    internal sealed class HarmonySnapshot
    {
        private MethodBase[] _keys = [];
        private byte[][] _values = [];
        private int _count = -1;

        internal void Reset() => _count = -1;

        /// <summary>True only when the state holds exactly the method and patch-info array references seen at <see cref="Remember"/>, in order.</summary>
        internal bool Unchanged()
        {
            Dictionary<MethodBase, byte[]>? state = HarmonyState;
            if (state == null) return false;
            lock (state)
            {
                if (state.Count != _count) return false;
                int i = 0;
                foreach (KeyValuePair<MethodBase, byte[]> entry in state)
                {
                    if (!ReferenceEquals(entry.Key, _keys[i]) || !ReferenceEquals(entry.Value, _values[i])) return false;
                    i++;
                }
                return true;
            }
        }

        internal void Remember()
        {
            Dictionary<MethodBase, byte[]>? state = HarmonyState;
            if (state == null) return;
            lock (state)
            {
                if (_keys.Length < state.Count) { _keys = new MethodBase[state.Count * 2]; _values = new byte[state.Count * 2][]; }
                int i = 0;
                foreach (KeyValuePair<MethodBase, byte[]> entry in state) { _keys[i] = entry.Key; _values[i] = entry.Value; i++; }
                _count = state.Count;
            }
        }
    }
    /// <summary>
    /// Foreign Harmony patches on the game or Halfling modules disable beam optimizations. The only exemption is the bench's
    /// phase timing (<see cref="BenchPhaseTiming(KnownLoaderPatches.Registration)"/>): a prefix + finalizer pair on
    /// FastParallel.For and its wait loop that only reads timestamps.
    /// </summary>
    internal static bool Compatible(out string? error)
    {
        try
        {
            var view = HarmonyPatchIdentity.ReadRuntimeView();
            var loader = KnownLoaderPatches.Validate(view.Registrations, view.LoaderModules);
            error = FirstForeign(view.Registrations, loader.Allows);
            return error == null;
        }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    /// <summary>The first registration on the game or Halfling modules that is neither ours, a validated loader patch nor the bench timing.</summary>
    internal static string? FirstForeign(IEnumerable<KnownLoaderPatches.Registration> registrations, Func<KnownLoaderPatches.Registration, bool> loaderAllows)
    {
        foreach (var registration in registrations)
        {
            MethodBase target = registration.Target;
            if (target.Module != typeof(BeamEmitter).Module && target.Module != typeof(World).Module) continue;
            if (registration.Owner == Patcher.HarmonyId || loaderAllows(registration) || BenchPhaseTiming(registration)) continue;
            return "Foreign patch on a beam dependency module: " + KnownLoaderPatches.Describe(registration);
        }
        return null;
    }

    /// <summary>Harmony id of E:\DEV\cosmoteer\Bench src/FramePhaseTiming.cs (BENCH_PHASE_TIMING=1).</summary>
    internal const string BenchPhaseTimingOwner = "morgott.bench.phase-timing";
    private const string BenchPhaseTimingType = "Bench.FramePhaseTiming";
    private static readonly MethodInfo FastParallelFor = AccessTools.Method(typeof(FastParallel), nameof(FastParallel.For));

    /// <summary>Exactly the bench phase-timing registrations: owner, target (FastParallel.For or its _WaitUntilFinished local
    /// function), hook kind and hook method (Bench.FramePhaseTiming.ForPrefix/ForFinalizer/WaitPrefix/WaitFinalizer).</summary>
    internal static bool BenchPhaseTiming(KnownLoaderPatches.Registration r) => r.InnerMethod == null && BenchPhaseTiming(r.Target, r.Owner, r.HookKind, r.Hook);

    internal static bool BenchPhaseTiming(MethodBase target, string owner, KnownLoaderPatches.Kind kind, MethodInfo hook)
    {
        if (owner != BenchPhaseTimingOwner || hook.DeclaringType?.FullName != BenchPhaseTimingType) return false;
        string prefix;
        if (SameMethod(target, FastParallelFor)) prefix = "For";
        else if (target.DeclaringType == typeof(FastParallel) && target.Name.Contains("g___WaitUntilFinished|", StringComparison.Ordinal)) prefix = "Wait";
        else return false;
        return kind switch
        {
            KnownLoaderPatches.Kind.Prefix => hook.Name == prefix + "Prefix",
            KnownLoaderPatches.Kind.Finalizer => hook.Name == prefix + "Finalizer",
            _ => false,
        };
    }

    /// <summary>Engine annotations say non-null where runtime attachment fields can be null; read the type defensively.</summary>
    private static Type? RuntimeType(object? value) => value?.GetType();

    /// <summary>
    /// Exact sim/game mode pairs whose overrides reachable from the worker path (CanDamage, CanAttack, AreEnemies/AreAllies,
    /// IsInvulnerable, IsHumanPlayerAllegiance; NativeDependencies) only read synced sim state: no local player, no writes
    /// except GetPlayerState's add of a missing player, which PlayerKnown/ExistingPlayer route to native. Any other pair runs native.
    /// </summary>
    private static readonly (Type Sim, Type Game)[] AuditedModes =
    [
        (typeof(CreativeSimModeManager), typeof(CreativeGameModeManager)), (typeof(CareerSimModeManager), typeof(CareerGameModeManager)),
        (typeof(BuildBattleSimModeManager), typeof(BuildBattleGameModeManager)), (typeof(DominationSimModeManager), typeof(DominationGameModeManager)),
        (typeof(EliminationSimModeManager), typeof(EliminationGameModeManager)), (typeof(ArenaSimModeManager), typeof(ArenaGameModeManager)),
    ];
    internal static bool AuditedMode(SimRoot sim)
    {
        if (RuntimeType(sim.Game) != typeof(GameRoot)) return false;
        Type? simMode = RuntimeType(sim.Mode), gameMode = RuntimeType(sim.Game!.Mode);
        foreach ((Type s, Type g) in AuditedModes) if (simMode == s && gameMode == g) return true;
        return false;
    }

    private static readonly HashSet<Type> AuditedModifiers =
    [
        typeof(BuffModifier), typeof(ScaledBuffModifier), typeof(BuffRemapModifier), typeof(EffectScaleModifier), typeof(ScaledEffectScaleModifier),
    ];
    /// <summary>Exact ModifiableFloat/ModifiableAngle/ModifiableTime whose modifiers only read buffs and the effect scale (no status sources).</summary>
    internal static bool SafeModifiable(object? value)
    {
        ValueModifier[]? modifiers;
        if (RuntimeType(value) == typeof(ModifiableFloat)) modifiers = ((ModifiableFloat)value!).Modifiers;
        else if (RuntimeType(value) == typeof(ModifiableAngle)) modifiers = ((ModifiableAngle)value!).Modifiers;
        else if (RuntimeType(value) == typeof(ModifiableTime)) modifiers = ((ModifiableTime)value!).Modifiers;
        else return false;
        if (modifiers == null) return true;
        foreach (ValueModifier modifier in modifiers)
            if (RuntimeType(modifier) is not { } type || !AuditedModifiers.Contains(type)) return false;
        return true;
    }

    /// <summary>
    /// GetCurrentRange, GetFireTarget/GetShipTarget and the rule values of lines 1055-1079 and the query, before any of them is
    /// called. The target getters dispatch through Emitter._getTargetFrom; only the exact FixedWeapon/TurretWeapon graph that
    /// <see cref="TargetGraphVetted"/> accepts (no lazy sight or bounding refresh, exact targets, commands and filters) is called.
    /// </summary>
    internal static bool QueryGraphVetted(BeamEmitter beam, SimRoot sim, [NotNullWhen(false)] out string? why)
    {
        BeamEmitterRules rules = beam.Rules;
        why = null;
        if (rules.StretchRange != null) why = "stretch range";
        else if (!SafeModifiable(rules.Range) || (rules.SecondaryWidth != null && !SafeModifiable(rules.SecondaryWidth)) ||
            (rules.RandomOffsetRadius is { } radius && (!SafeModifiable(radius.Min) || !SafeModifiable(radius.Max)))) why = "range modifier";
        else if (beam._getTargetFrom is { } provider)
        {
            try { why = TargetGraphVetted(beam, provider, sim); }
            finally { Array.Clear(Relevant); _relevantCount = 0; }
        }
        return why == null;
    }

    // Main thread only: ships the target graph reaches, each checked by SafeShip.
    private static readonly Ship?[] Relevant = new Ship?[36];
    private static int _relevantCount;

    /// <summary>
    /// The target getter graph of <paramref name="receiver"/> (GetShipTarget/GetFireTarget through its provider) reads only
    /// exact, cached, query-stable state; null when vetted, else a constant reason. No geometry, target, filter, modifier or
    /// custom-comparer callback is invoked here; known auto-property readers are covered by the engine file pins and the
    /// foreign-module guard.
    /// </summary>
    private static string? TargetGraphVetted(BeamEmitter receiver, Weapon provider, SimRoot sim)
    {
        _relevantCount = 0;
        bool turret = Exact<TurretWeapon>(provider);
        if (!Exact<BeamEmitter>(receiver) || !(turret || Exact<FixedWeapon>(provider)) || sim.GetType() != typeof(SimRoot)) return "target graph: provider type";
        if (!AuditedMode(sim)) return "target graph: mode";
        Guid core = typeof(object).Module.ModuleVersionId;
        if (core != new Guid("77d2994f-32f8-4ff2-8313-7ebf44feba98") && core != new Guid("47f87616-cc44-40db-91db-a39140060003")) return "target graph: runtime";
        if (!Exact<Part>(receiver.Part) || !Exact<Part>(provider.Part) ||
            receiver.Rules.GetType() != typeof(BeamEmitterRules) || provider.Rules.GetType() != (turret ? typeof(TurretWeaponRules) : typeof(FixedWeaponRules)) ||
            !Exact<BeamEmitter>(provider._targetingEmitter)) return "target graph: provider shape";
        if (turret && TurretGraph((TurretWeapon)provider) is { } turretWhy) return turretWhy;
        var targeting = (BeamEmitter)provider._targetingEmitter;
        if (!Exact<Part>(targeting.Part) || targeting.Rules.GetType() != typeof(BeamEmitterRules) ||
            !AddShip(receiver.Part.Ship) || !AddShip(provider.Part.Ship) || !AddShip(targeting.Part.Ship)) return "target graph: targeting emitter";
        Ship providerShip = provider.Part.Ship!;
        if (!Exact<WeaponManager>(providerShip.Weapons)) return "target graph: weapon manager";
        if (provider.Rules.AllowDirectControl && provider.DirectControlBinding != null && providerShip.Weapons.DirectControlInput != null) return "target graph: direct control";
        ModifiableFloat range = targeting.Rules.Range;
        if (!Exact<ModifiableFloat>(range) || range.Modifiers is { Length: > 0 } || targeting.Rules.StretchRange != null) return "target graph: targeting range";
        var coverage = providerShip.Metadata.CustomWeaponCoverages;
        if (!Exact<Dictionary<(PartSaveData, ID<PartComponentRules>), MPValue<WeaponCoverage>>>(coverage) ||
            !ReferenceEquals(coverage.Comparer, EqualityComparer<(PartSaveData, ID<PartComponentRules>)>.Default)) return "target graph: coverage";
        if (!Exact<TargetManager>(provider.ExplicitTargets)) return "target graph: target manager";
        List<WeaponTarget> targets = provider.ExplicitTargets._targets;
        if (!Exact<List<WeaponTarget>>(targets) || targets.Count > 32) return "target graph: target list";
        if (!SafeProhibitFilter(provider.Rules.ProhibitTargetPartsFilter)) return "target graph: prohibit filter";
        foreach (WeaponTarget candidate in CollectionsMarshal.AsSpan(targets))
        {
            if (!Exact<WeaponTarget>(candidate)) return "target graph: explicit target";
            if (!candidate.IsConfirmed) continue;
            if (Exact<Ship>(candidate.Target)) { if (!AddShip((Ship)candidate.Target)) return "target graph: explicit target"; }
            else if (Exact<Part>(candidate.Target))
            {
                var part = (Part)candidate.Target;
                if (!SafePart(part) || !AddShip(part.Ship)) return "target graph: explicit part";
            }
            else return "target graph: explicit target";
        }
        CommandManager commands = providerShip.Commands;
        if (!Exact<CommandManager>(commands) || !Exact<List<Command>>(commands._commands) || commands._commands.Count > 32) return "target graph: commands";
        foreach (Command command in CollectionsMarshal.AsSpan(commands._commands))
        {
            if (RuntimeType(command)?.Module.ModuleVersionId != GameMvid) return "target graph: foreign command";
            if (!command.IsConfirmed) continue;
            if (command is IAttackCommand)
            {
                if (command.GetType() != typeof(AttackCommand) || !AddShip(((AttackCommand)command)._target)) return "target graph: attack command";
            }
            break;
        }
        for (int i = 0; i < _relevantCount; i++) if (UnsafeShip(sim, Relevant[i]) is { } shipWhy) return shipWhy;
        if (sim.CurrentActionSourcePlayer is { } source && !ExistingPlayer(sim.Game, source.PlayerId, out _)) return "target graph: action source player";
        World world = sim.PhysicsWorld;
        return Exact<World>(world) && NativeWorldCallbacks(world) && Exact<ContactManager>(world.ContactManager) &&
            Exact<DynamicTreeBroadPhase<BodyFixtureProxy>>(world.ContactManager.BroadPhase) ? null : "target graph: world";
    }
    /// <summary>
    /// TurretWeapon.GetFireTarget (TurretWeapon.cs:386-401) on top of the Weapon graph vetted above: the aimed Target, then
    /// (no auto-fire toggle) the base explicit target plus IsTargetInArc. Range: GetTurretRange Valid/Normal (1248-1295)
    /// with no stretch and unmodified ValidRange / targeting emitter range, coverage clamp; arc: GetBaseArc Valid/Normal
    /// with unmodified ValidArc / FiringArc, coverage arc; HasSpecificPartInSights (Weapon.cs:1089) reads part geometry.
    /// </summary>
    private static string? TurretGraph(TurretWeapon turret)
    {
        TurretWeaponRules rules = turret.Rules;
        ITarget? aimed = turret.Target;
        if (Exact<Ship>(aimed)) { if (!AddShip((Ship)aimed)) return "target graph: turret aim"; }
        else if (Exact<Part>(aimed)) { if (!SafePart((Part)aimed) || !AddShip(((Part)aimed).Ship)) return "target graph: turret aim part"; }
        else if (aimed != null) return "target graph: turret aim";
        // IsAutoFiring reads an arbitrary toggle implementation; it is reached unless the aimed target is returned at once.
        if (turret._autoFireToggle != null && (aimed == null || rules.AllowAimAtProhibitedTarget)) return "target graph: turret auto-fire toggle";
        return Unmodified(rules.ValidRange) && Unmodified(rules.ValidArc) && Unmodified(rules.FiringArc) ? null : "target graph: turret range/arc modifier";
    }
    private static bool Unmodified(object? value) => value switch
    {
        null => true,
        ModifiableFloat f => Exact<ModifiableFloat>(f) && f.Modifiers is null or { Length: 0 },
        ModifiableAngle a => Exact<ModifiableAngle>(a) && a.Modifiers is null or { Length: 0 },
        _ => false,
    };
    private static bool Exact<T>([NotNullWhen(true)] object? value) => RuntimeType(value) == typeof(T);
    private static readonly MethodInfo NativeBroadWrapper = AccessTools.Method(typeof(World), "RayCastCallbackBroadPhaseWrapper");
    private static readonly MethodInfo NativeFixtureWrapper = AccessTools.Method(typeof(World), "RayCastCallbackFixturePhaseWrapper");
    private static bool NativeWorldCallbacks(World world) =>
        NativeCallback(world._rayCastCallbackBroadPhaseWrapper, NativeBroadWrapper, world) &&
        NativeCallback(world._rayCastCallbackFixturePhaseWrapper, NativeFixtureWrapper, world);
    private static bool AddShip(Ship? ship)
    {
        if (!Exact<Ship>(ship) || _relevantCount >= Relevant.Length) return false;
        Relevant[_relevantCount++] = ship; return true;
    }
    private static bool ExistingPlayer(GameRoot? game, int player, out int team)
    {
        team = 0;
        if (!Exact<GameRoot>(game)) return false;
        var players = game._playerStates;
        if (!Exact<SortedDictionary<int, PlayerState>>(players) || !ReferenceEquals(players.Comparer, Comparer<int>.Default) ||
            !players.TryGetValue(player, out PlayerState? state) || !Exact<PlayerState>(state)) return false;
        team = state.Team; return true;
    }
    /// <summary>Null when the ship's target-relevant caches are exact and current (no lazy sight or bounding refresh), else why not.</summary>
    private static string? UnsafeShip(SimRoot sim, Ship? ship)
    {
        if (!Exact<Ship>(ship) || !ReferenceEquals(ship._root, sim)) return "target graph: ship";
        if (ship.SpecialSightProvider != null) return "target graph: special sight";
        if (!Exact<PartsManager>(ship.Parts) || !Exact<ShipMetadata>(ship.Metadata)) return "target graph: ship shape";
        if (ship.Parts._isBoundingCircleDirty || !ship.Parts._cachedBoundingCircle.HasValue) return "target graph: bounding circle dirty";
        if (!ExistingPlayer(sim.Game, ship.Metadata.PlayerIndex, out int team)) return "target graph: player state";
        var manager = sim.Ships;
        if (!Exact<SimShipsManager>(manager)) return "target graph: sight cache stale";
        var sight = manager._detSightCirclesByTeam;
        return Exact<ConcurrentDictionary<int, SimShipsManager.TeamSightCircles>>(sight) &&
            ReferenceEquals(sight.Comparer, EqualityComparer<int>.Default) && sight.TryGetValue(team, out var cache) &&
            Exact<SimShipsManager.TeamSightCircles>(cache) && cache.RefreshNum == manager._sightCircleRefreshBuster ? null : "target graph: sight cache stale";
    }
    private static bool SafeProhibitFilter(EffectFilter? filter) => filter == null || (filter.GetType() == typeof(EffectFilter) &&
        filter.OnlyStatuses is null or { Length: 0 } && filter.ExcludeStatuses is null or { Length: 0 } &&
        SafeSet(filter.OnlyPartCategories) && SafeSet(filter.ExcludePartCategories) &&
        filter.IgnoreInvulnerability && filter.Friendlies.HasValue && filter.Enemies.HasValue && filter.Neutrals.HasValue && filter.Junk.HasValue);
    private static bool SafePart([NotNullWhen(true)] Part? part) => Exact<Part>(part) && Exact<PartRules>(part.Rules) &&
        Exact<HashSet<ID<PartCategory>>>(part.Rules.TypeCategories) && SafeSet(part.Rules.TypeCategories);

    /// <summary>Exact audited shapes of everything the beam eligibility check reads that is fixed per beam.</summary>
    internal static bool StaticEligible(BeamEmitter beam, [NotNullWhen(false)] out string? why)
    {
        BeamEmitterRules rules = beam.Rules;
        why = null;
        if (rules.ColliderOverlapTest) why = "collider overlap test";
        else if (!NativeCallback(beam._validateHit, NativeValidateHit, beam)) why = "hit validator";
        else if (!SafeFilter(rules.ShieldCollisions) || !SafeFilter(rules.AttenuatorCollisions) || !SafeFilter(rules.SecondaryFilter) ||
            (rules.SecondaryOverrideFilter != null && !SafeFilter(rules.SecondaryOverrideFilter))) why = "filter shape";
        else if (rules.SecondaryWidth != null && rules.SecondaryWidth.GetType() != typeof(ModifiableFloat)) why = "secondary width type";
        else if (RuntimeType(rules.Range) != typeof(ModifiableFloat)) why = "range type";
        else if (RuntimeType(beam.Ship?.Physics) != typeof(ShipPhysics) || RuntimeType(beam.Ship!.Metadata) == null || RuntimeType(beam.Sim) == null) why = "ship shape";
        else if (!PlayerKnown(beam.Sim!, beam.Ship.Metadata.PlayerIndex) || !PlayerKnown(beam.Sim!, beam.Sim!.CurrentActionSourcePlayer?.PlayerId ?? beam.Ship.Metadata.PlayerIndex)) why = "player state";
        return why == null;
    }
    internal static bool SameMethod(MethodBase a, MethodBase b) => a.MetadataToken == b.MetadataToken && a.Module == b.Module;
    private static bool NativeCallback(Delegate? callback, MethodInfo method, object target) =>
        callback is { HasSingleTarget: true } && ReferenceEquals(callback.Target, target) && SameMethod(callback.Method, method);
    private static bool SafeSet(HashSet<ID<PartCategory>>? set) => set == null ||
        (set.GetType() == typeof(HashSet<ID<PartCategory>>) && ReferenceEquals(set.Comparer, EqualityComparer<ID<PartCategory>>.Default));
    internal static bool SafeFilter(EffectFilter? filter) => filter != null && filter.GetType() == typeof(EffectFilter) &&
        filter.OnlyStatuses is null or { Length: 0 } && filter.ExcludeStatuses is null or { Length: 0 } &&
        filter.OnlyBulletCategories == null && filter.ExcludeBulletCategories == null &&
        SafeSet(filter.OnlyPartCategories) && SafeSet(filter.ExcludePartCategories);

    /// <summary>
    /// The allegiance checks resolve players through GameRoot.GetPlayerState, which adds a missing player (a write).
    /// Indexes -1..-4 short-circuit before the lookup in SimModeManager.AreEnemies/AreAllies.
    /// </summary>
    internal static bool PlayerKnown(SimRoot sim, int player) => player is -1 or -2 or -3 or -4 ||
        (sim.Game is { } game && game._playerStates.GetType() == typeof(SortedDictionary<int, PlayerState>) &&
        ReferenceEquals(game._playerStates.Comparer, Comparer<int>.Default) && game._playerStates.ContainsKey(player));

    private static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    /// <summary>A worker result against the native one, bit for bit, including the structural hit order (null when equal).</summary>
    internal static string? Difference(in HitInfo expected, in HitInfo actual)
    {
        if (!Same(expected.Length, actual.Length)) return "Length";
        if (!Same(expected.EndPoint, actual.EndPoint)) return "EndPoint";
        if (!Same(expected.Operational.WorldPoint, actual.Operational.WorldPoint) || !Same(expected.Operational.WorldNormal, actual.Operational.WorldNormal)) return "Operational point";
        if (!SameHit(expected.Operational.Hit, actual.Operational.Hit)) return "Operational hit";
        if (!SameStructural(expected.Structural, actual.Structural)) return "Structural";
        if ((expected.AllStructuralHits == null) != (actual.AllStructuralHits == null)) return "AllStructuralHits presence";
        if (expected.AllStructuralHits != null)
        {
            if (expected.AllStructuralHits.Count != actual.AllStructuralHits!.Count) return "AllStructuralHits count";
            for (int i = 0; i < expected.AllStructuralHits.Count; i++)
                if (!SameStructural(expected.AllStructuralHits[i], actual.AllStructuralHits[i])) return "AllStructuralHits[" + i + "]";
        }
        return null;
    }
    private static bool SameHit(HitObject a, HitObject b) => ReferenceEquals(a.Part, b.Part) && ReferenceEquals(a.Collider, b.Collider) &&
        ReferenceEquals(a.Shield, b.Shield) && ReferenceEquals(a.Crew, b.Crew) && ReferenceEquals(a.Attenuator, b.Attenuator);
    private static bool SameStructural(StructuralHitInfo a, StructuralHitInfo b) => ReferenceEquals(a.Part, b.Part) && ReferenceEquals(a.Collider, b.Collider) &&
        Same(a.WorldPoint, b.WorldPoint) && Same(a.WorldNormal, b.WorldNormal);
    private static bool Same(V a, V b) => Same(a.X, b.X) && Same(a.Y, b.Y);
}
